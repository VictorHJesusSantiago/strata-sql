using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using Strata.Core.Storage;
using Strata.Core.Storage.Checksums;
using Strata.Core.Wal;

namespace Strata.Core.Wal.GroupCommit;

public enum GroupCommitTriggerReason : byte
{
    None = 0,
    MaxBytesReached = 1,
    MaxRecordsReached = 2,
    CommitSiblingsReached = 3,
    CommitDelayExpired = 4,
    ExplicitFlush = 5
}

public sealed record GroupCommitTicket(
    long TicketId,
    long TransactionId,
    long TargetLsn,
    long EnqueuedAtTicks,
    bool IsSatisfied,
    long? FlushedInBatchId);

public sealed record GroupCommitFlushBatch(
    long BatchId,
    long MinLsn,
    long MaxLsn,
    int RecordCount,
    int CommitRecordCount,
    int SatisfiedTicketCount,
    int SerializedBytes,
    uint BatchCrc32C,
    GroupCommitTriggerReason TriggerReason,
    IReadOnlyList<WalRecord> Records,
    IReadOnlyList<GroupCommitTicket> SatisfiedTickets,
    byte[] FrameBytes);

public sealed record GroupCommitBufferStats(
    long NextLsn,
    long DurableLsn,
    int PendingRecordCount,
    int PendingByteCount,
    int PendingCommitWaiterCount,
    long TotalEnqueuedRecords,
    long TotalFlushedBatches,
    long TotalFlushedRecords,
    long TotalFlushedBytes,
    long TotalPiggybackedCommits,
    long RejectedWrites,
    int MaxObservedBatchRecords,
    double AverageBatchRecords);

/// <summary>
/// Stages WAL records and commit waiters into coalesced group-commit epochs,
/// amortizing sync overhead with commit-delay/sibling batching and CRC-32C framing.
/// </summary>
public sealed class WalGroupCommitBuffer
{
    public const int BatchHeaderSize = 32;
    public const int BatchTrailerSize = 4;
    private static readonly byte[] BatchMagic = [0x47, 0x43, 0x42, 0x31];

    private sealed class StagedEntry
    {
        public StagedEntry(WalRecord record, int serializedSize, long enqueuedAtTicks)
        {
            Record = record;
            SerializedSize = serializedSize;
            EnqueuedAtTicks = enqueuedAtTicks;
        }

        public WalRecord Record { get; }
        public int SerializedSize { get; }
        public long EnqueuedAtTicks { get; }
    }

    private sealed class WaiterState
    {
        public WaiterState(long ticketId, long transactionId, long targetLsn, long enqueuedAtTicks)
        {
            TicketId = ticketId;
            TransactionId = transactionId;
            TargetLsn = targetLsn;
            EnqueuedAtTicks = enqueuedAtTicks;
        }

        public long TicketId { get; }
        public long TransactionId { get; }
        public long TargetLsn { get; }
        public long EnqueuedAtTicks { get; }
        public bool IsSatisfied { get; set; }
        public long? FlushedInBatchId { get; set; }

        public GroupCommitTicket ToSnapshot()
        {
            return new GroupCommitTicket(
                TicketId,
                TransactionId,
                TargetLsn,
                EnqueuedAtTicks,
                IsSatisfied,
                FlushedInBatchId);
        }
    }

    private readonly object _sync = new();
    private readonly int _maxBufferBytes;
    private readonly int _maxBatchBytes;
    private readonly int _maxBatchRecords;
    private readonly int _minCommitSiblings;
    private readonly long _commitDelayTicks;

    private readonly List<StagedEntry> _pending = new();
    private readonly Dictionary<long, WaiterState> _tickets = new();
    private readonly List<WaiterState> _pendingWaiters = new();

    private long _nextLsn;
    private long _durableLsn;
    private long _nextBatchId = 1;
    private long _nextTicketId = 1;
    private int _pendingPayloadBytes;

    private long _totalEnqueuedRecords;
    private long _totalFlushedBatches;
    private long _totalFlushedRecords;
    private long _totalFlushedBytes;
    private long _totalPiggybackedCommits;
    private long _rejectedWrites;
    private int _maxObservedBatchRecords;

    public WalGroupCommitBuffer(
        long initialNextLsn = 1,
        int maxBufferBytes = 4 * 1024 * 1024,
        int maxBatchBytes = 256 * 1024,
        int maxBatchRecords = 256,
        int minCommitSiblings = 2,
        long commitDelayTicks = 500)
    {
        if (initialNextLsn < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(initialNextLsn), "Initial LSN must be >= 1.");
        }
        if (maxBufferBytes < 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBufferBytes), "Max buffer bytes must be >= 1024.");
        }
        if (maxBatchBytes < 256 || maxBatchBytes > maxBufferBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxBatchBytes),
                "Max batch bytes must be between 256 and maxBufferBytes.");
        }
        if (maxBatchRecords < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBatchRecords), "Max batch records must be >= 1.");
        }
        if (minCommitSiblings < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(minCommitSiblings), "Min commit siblings must be >= 1.");
        }
        if (commitDelayTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(commitDelayTicks), "Commit delay ticks cannot be negative.");
        }

        _nextLsn = initialNextLsn;
        _durableLsn = initialNextLsn - 1;
        _maxBufferBytes = maxBufferBytes;
        _maxBatchBytes = maxBatchBytes;
        _maxBatchRecords = maxBatchRecords;
        _minCommitSiblings = minCommitSiblings;
        _commitDelayTicks = commitDelayTicks;
    }

    public int MaxBufferBytes => _maxBufferBytes;
    public int MaxBatchBytes => _maxBatchBytes;
    public int MaxBatchRecords => _maxBatchRecords;
    public int MinCommitSiblings => _minCommitSiblings;
    public long CommitDelayTicks => _commitDelayTicks;

    public long NextLsn
    {
        get
        {
            lock (_sync)
            {
                return _nextLsn;
            }
        }
    }

    public long DurableLsn
    {
        get
        {
            lock (_sync)
            {
                return _durableLsn;
            }
        }
    }

    public int PendingRecordCount
    {
        get
        {
            lock (_sync)
            {
                return _pending.Count;
            }
        }
    }

    public long AppendRecord(
        long transactionId,
        WalRecordType type,
        string tableName,
        long key,
        byte[]? payload = null,
        long currentTicks = 0)
    {
        if (!TryAppendRecord(transactionId, type, tableName, key, payload, currentTicks, out long assignedLsn))
        {
            throw new StrataStorageException(
                "ST7101",
                $"WAL group commit buffer capacity ({_maxBufferBytes} bytes) exceeded.");
        }

        return assignedLsn;
    }

    public bool TryAppendRecord(
        long transactionId,
        WalRecordType type,
        string tableName,
        long key,
        byte[]? payload,
        long currentTicks,
        out long assignedLsn)
    {
        ValidateAppendArguments(transactionId, type, currentTicks);
        string normalizedTable = tableName ?? string.Empty;
        byte[] payloadCopy = CopyPayload(payload);
        int recordSize = ComputeSerializedRecordSize(normalizedTable, payloadCopy.Length);

        lock (_sync)
        {
            int projectedTotalBytes = BatchHeaderSize + BatchTrailerSize + _pendingPayloadBytes + recordSize;
            if (projectedTotalBytes > _maxBufferBytes)
            {
                _rejectedWrites += 1;
                assignedLsn = 0;
                return false;
            }

            long lsn = _nextLsn++;
            WalRecord record = new(lsn, transactionId, type, normalizedTable, key, payloadCopy);
            _pending.Add(new StagedEntry(record, recordSize, currentTicks));
            _pendingPayloadBytes += recordSize;
            _totalEnqueuedRecords += 1;
            assignedLsn = lsn;
            return true;
        }
    }

    public void StageExistingRecord(WalRecord record, long currentTicks = 0)
    {
        ArgumentNullException.ThrowIfNull(record);
        ValidateAppendArguments(record.TransactionId, record.Type, currentTicks);
        if (record.Lsn < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(record), "Record LSN must be >= 1.");
        }

        string normalizedTable = record.TableName ?? string.Empty;
        byte[] payloadCopy = CopyPayload(record.Payload);
        int recordSize = ComputeSerializedRecordSize(normalizedTable, payloadCopy.Length);

        lock (_sync)
        {
            if (record.Lsn < _nextLsn)
            {
                throw new InvalidOperationException(
                    $"Cannot stage out-of-order LSN {record.Lsn}; expected >= {_nextLsn}.");
            }

            int projectedTotalBytes = BatchHeaderSize + BatchTrailerSize + _pendingPayloadBytes + recordSize;
            if (projectedTotalBytes > _maxBufferBytes)
            {
                _rejectedWrites += 1;
                throw new StrataStorageException(
                    "ST7101",
                    $"WAL group commit buffer capacity ({_maxBufferBytes} bytes) exceeded.");
            }

            WalRecord sanitized = new(record.Lsn, record.TransactionId, record.Type, normalizedTable, record.Key, payloadCopy);
            _pending.Add(new StagedEntry(sanitized, recordSize, currentTicks));
            _pendingPayloadBytes += recordSize;
            _nextLsn = record.Lsn + 1;
            _totalEnqueuedRecords += 1;
        }
    }

    public GroupCommitTicket AppendCommitAndAwait(
        long transactionId,
        long currentTicks,
        string tableName = "",
        long key = 0,
        byte[]? payload = null)
    {
        if (transactionId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(transactionId), "Commit transaction ID must be > 0.");
        }
        if (currentTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTicks), "Timestamp cannot be negative.");
        }

        string normalizedTable = tableName ?? string.Empty;
        byte[] payloadCopy = CopyPayload(payload);
        int recordSize = ComputeSerializedRecordSize(normalizedTable, payloadCopy.Length);

        lock (_sync)
        {
            int projectedTotalBytes = BatchHeaderSize + BatchTrailerSize + _pendingPayloadBytes + recordSize;
            if (projectedTotalBytes > _maxBufferBytes)
            {
                _rejectedWrites += 1;
                throw new StrataStorageException(
                    "ST7101",
                    $"WAL group commit buffer capacity ({_maxBufferBytes} bytes) exceeded.");
            }

            long commitLsn = _nextLsn++;
            WalRecord record = new(commitLsn, transactionId, WalRecordType.Commit, normalizedTable, key, payloadCopy);
            _pending.Add(new StagedEntry(record, recordSize, currentTicks));
            _pendingPayloadBytes += recordSize;
            _totalEnqueuedRecords += 1;

            return RegisterWaiterUnsafe(transactionId, commitLsn, currentTicks);
        }
    }

    public GroupCommitTicket RegisterCommitWaiter(long transactionId, long targetLsn, long currentTicks)
    {
        if (transactionId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(transactionId), "Transaction ID must be > 0.");
        }
        if (targetLsn < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(targetLsn), "Target LSN must be >= 1.");
        }
        if (currentTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTicks), "Timestamp cannot be negative.");
        }

        lock (_sync)
        {
            return RegisterWaiterUnsafe(transactionId, targetLsn, currentTicks);
        }
    }

    public GroupCommitTriggerReason EvaluateFlushTrigger(long currentTicks, int? activeSiblingOverride = null)
    {
        if (currentTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTicks), "Timestamp cannot be negative.");
        }
        if (activeSiblingOverride is < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(activeSiblingOverride),
                "Active sibling override cannot be negative.");
        }

        lock (_sync)
        {
            return EvaluateTriggerUnsafe(currentTicks, activeSiblingOverride);
        }
    }

    public GroupCommitFlushBatch? TryFlushBatch(
        long currentTicks,
        bool force = false,
        int? activeSiblingOverride = null)
    {
        if (currentTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTicks), "Timestamp cannot be negative.");
        }
        if (activeSiblingOverride is < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(activeSiblingOverride),
                "Active sibling override cannot be negative.");
        }

        lock (_sync)
        {
            if (_pending.Count == 0)
            {
                return null;
            }

            GroupCommitTriggerReason trigger = EvaluateTriggerUnsafe(currentTicks, activeSiblingOverride);
            if (!force && trigger == GroupCommitTriggerReason.None)
            {
                return null;
            }

            if (trigger == GroupCommitTriggerReason.None)
            {
                trigger = GroupCommitTriggerReason.ExplicitFlush;
            }

            return DrainOneBatchUnsafe(trigger);
        }
    }

    public IReadOnlyList<GroupCommitFlushBatch> FlushAll(long currentTicks)
    {
        if (currentTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTicks), "Timestamp cannot be negative.");
        }

        lock (_sync)
        {
            List<GroupCommitFlushBatch> batches = new();
            while (_pending.Count > 0)
            {
                GroupCommitTriggerReason trigger = EvaluateTriggerUnsafe(currentTicks, null);
                if (trigger == GroupCommitTriggerReason.None)
                {
                    trigger = GroupCommitTriggerReason.ExplicitFlush;
                }
                batches.Add(DrainOneBatchUnsafe(trigger));
            }
            return batches;
        }
    }

    public GroupCommitFlushBatch? FlushToWal(WriteAheadLog wal, long currentTicks, bool force = true)
    {
        ArgumentNullException.ThrowIfNull(wal);
        GroupCommitFlushBatch? batch = TryFlushBatch(currentTicks, force);
        if (batch is null)
        {
            return null;
        }

        foreach (WalRecord rec in batch.Records)
        {
            wal.Append(rec.TransactionId, rec.Type, rec.TableName, rec.Key, rec.Payload);
        }

        return batch;
    }

    public bool TryGetTicket(long ticketId, out GroupCommitTicket? ticket)
    {
        lock (_sync)
        {
            if (_tickets.TryGetValue(ticketId, out WaiterState? state))
            {
                ticket = state.ToSnapshot();
                return true;
            }
            ticket = null;
            return false;
        }
    }

    public bool IsTicketSatisfied(long ticketId)
    {
        lock (_sync)
        {
            return _tickets.TryGetValue(ticketId, out WaiterState? state) && state.IsSatisfied;
        }
    }

    public int ClearUnflushedRecords()
    {
        lock (_sync)
        {
            int discarded = _pending.Count;
            _pending.Clear();
            _pendingPayloadBytes = 0;
            _nextLsn = _durableLsn + 1;

            foreach (WaiterState waiter in _pendingWaiters)
            {
                _tickets.Remove(waiter.TicketId);
            }
            _pendingWaiters.Clear();
            return discarded;
        }
    }

    public GroupCommitBufferStats GetStats()
    {
        lock (_sync)
        {
            int pendingTotalBytes = _pending.Count == 0
                ? 0
                : BatchHeaderSize + BatchTrailerSize + _pendingPayloadBytes;
            double avgBatch = _totalFlushedBatches == 0
                ? 0.0
                : (double)_totalFlushedRecords / _totalFlushedBatches;

            return new GroupCommitBufferStats(
                _nextLsn,
                _durableLsn,
                _pending.Count,
                pendingTotalBytes,
                _pendingWaiters.Count,
                _totalEnqueuedRecords,
                _totalFlushedBatches,
                _totalFlushedRecords,
                _totalFlushedBytes,
                _totalPiggybackedCommits,
                _rejectedWrites,
                _maxObservedBatchRecords,
                avgBatch);
        }
    }

    public static IReadOnlyList<WalRecord> DecodeBatchFrame(
        ReadOnlySpan<byte> frameBytes,
        out long batchId,
        out long minLsn,
        out long maxLsn)
    {
        if (frameBytes.Length < BatchHeaderSize + BatchTrailerSize)
        {
            throw new StrataStorageException(
                "ST7102",
                $"Group commit frame length ({frameBytes.Length}) is shorter than minimum envelope.");
        }

        if (!frameBytes.Slice(0, 4).SequenceEqual(BatchMagic))
        {
            throw new StrataStorageException("ST7102", "Invalid group commit batch magic bytes.");
        }

        int payloadBoundary = frameBytes.Length - BatchTrailerSize;
        uint storedBatchCrc = BinaryPrimitives.ReadUInt32LittleEndian(frameBytes.Slice(payloadBoundary, BatchTrailerSize));
        uint actualBatchCrc = Crc32CastagnoliChecksum.Compute(frameBytes.Slice(0, payloadBoundary));
        if (storedBatchCrc != actualBatchCrc)
        {
            throw new StrataStorageException(
                "ST7103",
                $"Group commit batch CRC-32C mismatch (expected 0x{storedBatchCrc:X8}, actual 0x{actualBatchCrc:X8}).");
        }

        batchId = BinaryPrimitives.ReadInt64LittleEndian(frameBytes.Slice(4, 8));
        minLsn = BinaryPrimitives.ReadInt64LittleEndian(frameBytes.Slice(12, 8));
        maxLsn = BinaryPrimitives.ReadInt64LittleEndian(frameBytes.Slice(20, 8));
        int recordCount = BinaryPrimitives.ReadInt32LittleEndian(frameBytes.Slice(28, 4));
        if (recordCount < 1)
        {
            throw new StrataStorageException("ST7104", $"Invalid batch record count: {recordCount}.");
        }

        List<WalRecord> decoded = new(recordCount);
        int pos = BatchHeaderSize;

        for (int i = 0; i < recordCount; i++)
        {
            if (pos + 37 > payloadBoundary)
            {
                throw new StrataStorageException("ST7104", "Truncated record header inside group commit batch.");
            }

            int recordStart = pos;
            long lsn = BinaryPrimitives.ReadInt64LittleEndian(frameBytes.Slice(pos, 8));
            pos += 8;
            long txId = BinaryPrimitives.ReadInt64LittleEndian(frameBytes.Slice(pos, 8));
            pos += 8;
            WalRecordType type = (WalRecordType)frameBytes[pos++];
            if (!Enum.IsDefined(type))
            {
                throw new StrataStorageException("ST7104", $"Unknown WAL record type {(byte)type} in batch.");
            }

            int tableLen = BinaryPrimitives.ReadInt32LittleEndian(frameBytes.Slice(pos, 4));
            pos += 4;
            if (tableLen < 0 || pos + tableLen + 16 > payloadBoundary)
            {
                throw new StrataStorageException("ST7104", "Invalid table name length inside batch record.");
            }

            string tableName = Encoding.UTF8.GetString(frameBytes.Slice(pos, tableLen));
            pos += tableLen;
            long key = BinaryPrimitives.ReadInt64LittleEndian(frameBytes.Slice(pos, 8));
            pos += 8;
            int dataLen = BinaryPrimitives.ReadInt32LittleEndian(frameBytes.Slice(pos, 4));
            pos += 4;
            if (dataLen < 0 || pos + dataLen + 4 > payloadBoundary)
            {
                throw new StrataStorageException("ST7104", "Invalid payload length inside batch record.");
            }

            byte[] payload = frameBytes.Slice(pos, dataLen).ToArray();
            pos += dataLen;

            uint storedRecCrc = BinaryPrimitives.ReadUInt32LittleEndian(frameBytes.Slice(pos, 4));
            uint actualRecCrc = Crc32CastagnoliChecksum.Compute(frameBytes.Slice(recordStart, pos - recordStart));
            if (storedRecCrc != actualRecCrc)
            {
                throw new StrataStorageException(
                    "ST7103",
                    $"Record LSN {lsn} CRC-32C mismatch inside group commit batch.");
            }

            pos += 4;
            decoded.Add(new WalRecord(lsn, txId, type, tableName, key, payload));
        }

        if (pos != payloadBoundary)
        {
            throw new StrataStorageException("ST7104", "Trailing unconsumed bytes inside group commit batch frame.");
        }

        return decoded;
    }

    private GroupCommitTicket RegisterWaiterUnsafe(long transactionId, long targetLsn, long currentTicks)
    {
        long ticketId = _nextTicketId++;
        WaiterState waiter = new(ticketId, transactionId, targetLsn, currentTicks);
        _tickets[ticketId] = waiter;

        if (targetLsn <= _durableLsn)
        {
            waiter.IsSatisfied = true;
            waiter.FlushedInBatchId = 0L;
        }
        else
        {
            _pendingWaiters.Add(waiter);
        }

        return waiter.ToSnapshot();
    }

    private GroupCommitTriggerReason EvaluateTriggerUnsafe(long currentTicks, int? activeSiblingOverride)
    {
        if (_pending.Count == 0)
        {
            return GroupCommitTriggerReason.None;
        }

        int currentBatchTotal = BatchHeaderSize + BatchTrailerSize + _pendingPayloadBytes;
        if (currentBatchTotal >= _maxBatchBytes)
        {
            return GroupCommitTriggerReason.MaxBytesReached;
        }
        if (_pending.Count >= _maxBatchRecords)
        {
            return GroupCommitTriggerReason.MaxRecordsReached;
        }

        int effectiveSiblings = activeSiblingOverride ?? _pendingWaiters.Count;
        if (_pendingWaiters.Count > 0 && effectiveSiblings >= _minCommitSiblings)
        {
            return GroupCommitTriggerReason.CommitSiblingsReached;
        }

        long referenceTicks = _pendingWaiters.Count > 0
            ? _pendingWaiters[0].EnqueuedAtTicks
            : _pending[0].EnqueuedAtTicks;
        if (currentTicks - referenceTicks >= _commitDelayTicks)
        {
            return GroupCommitTriggerReason.CommitDelayExpired;
        }

        return GroupCommitTriggerReason.None;
    }

    private GroupCommitFlushBatch DrainOneBatchUnsafe(GroupCommitTriggerReason trigger)
    {
        int selectedCount = 0;
        int selectedPayloadBytes = 0;
        int maxRecordPayloadBudget = _maxBatchBytes - BatchHeaderSize - BatchTrailerSize;

        while (selectedCount < _pending.Count && selectedCount < _maxBatchRecords)
        {
            int nextRecSize = _pending[selectedCount].SerializedSize;
            if (selectedCount > 0 && selectedPayloadBytes + nextRecSize > maxRecordPayloadBudget)
            {
                break;
            }
            selectedPayloadBytes += nextRecSize;
            selectedCount += 1;
        }

        long batchId = _nextBatchId++;
        int frameBytesTotal = BatchHeaderSize + selectedPayloadBytes + BatchTrailerSize;
        byte[] frameBytes = new byte[frameBytesTotal];

        List<WalRecord> batchRecords = new(selectedCount);
        int commitCount = 0;
        long minLsn = _pending[0].Record.Lsn;
        long maxLsn = _pending[selectedCount - 1].Record.Lsn;

        BatchMagic.CopyTo(frameBytes.AsSpan(0, 4));
        BinaryPrimitives.WriteInt64LittleEndian(frameBytes.AsSpan(4, 8), batchId);
        BinaryPrimitives.WriteInt64LittleEndian(frameBytes.AsSpan(12, 8), minLsn);
        BinaryPrimitives.WriteInt64LittleEndian(frameBytes.AsSpan(20, 8), maxLsn);
        BinaryPrimitives.WriteInt32LittleEndian(frameBytes.AsSpan(28, 4), selectedCount);

        int pos = BatchHeaderSize;
        for (int i = 0; i < selectedCount; i++)
        {
            WalRecord rec = _pending[i].Record;
            batchRecords.Add(rec);
            if (rec.Type == WalRecordType.Commit)
            {
                commitCount += 1;
            }

            pos = WriteRecordFrame(frameBytes.AsSpan(), pos, rec);
        }

        uint batchCrc = Crc32CastagnoliChecksum.Compute(frameBytes.AsSpan(0, pos));
        BinaryPrimitives.WriteUInt32LittleEndian(frameBytes.AsSpan(pos, BatchTrailerSize), batchCrc);

        _pending.RemoveRange(0, selectedCount);
        _pendingPayloadBytes -= selectedPayloadBytes;
        if (maxLsn > _durableLsn)
        {
            _durableLsn = maxLsn;
        }

        List<GroupCommitTicket> satisfiedTickets = new();
        for (int i = _pendingWaiters.Count - 1; i >= 0; i--)
        {
            WaiterState waiter = _pendingWaiters[i];
            if (waiter.TargetLsn <= _durableLsn)
            {
                waiter.IsSatisfied = true;
                waiter.FlushedInBatchId = batchId;
                satisfiedTickets.Add(waiter.ToSnapshot());
                _pendingWaiters.RemoveAt(i);
            }
        }
        satisfiedTickets.Reverse();

        _totalFlushedBatches += 1;
        _totalFlushedRecords += selectedCount;
        _totalFlushedBytes += frameBytesTotal;
        if (satisfiedTickets.Count > 1)
        {
            _totalPiggybackedCommits += satisfiedTickets.Count - 1;
        }
        if (selectedCount > _maxObservedBatchRecords)
        {
            _maxObservedBatchRecords = selectedCount;
        }

        return new GroupCommitFlushBatch(
            batchId,
            minLsn,
            maxLsn,
            selectedCount,
            commitCount,
            satisfiedTickets.Count,
            frameBytesTotal,
            batchCrc,
            trigger,
            batchRecords,
            satisfiedTickets,
            frameBytes);
    }

    private static int WriteRecordFrame(Span<byte> destination, int offset, WalRecord record)
    {
        int start = offset;
        byte[] tableBytes = Encoding.UTF8.GetBytes(record.TableName);
        byte[] payload = record.Payload;

        BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(offset, 8), record.Lsn);
        offset += 8;
        BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(offset, 8), record.TransactionId);
        offset += 8;
        destination[offset++] = (byte)record.Type;
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(offset, 4), tableBytes.Length);
        offset += 4;
        tableBytes.CopyTo(destination.Slice(offset, tableBytes.Length));
        offset += tableBytes.Length;
        BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(offset, 8), record.Key);
        offset += 8;
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(offset, 4), payload.Length);
        offset += 4;
        payload.CopyTo(destination.Slice(offset, payload.Length));
        offset += payload.Length;

        uint crc = Crc32CastagnoliChecksum.Compute(destination.Slice(start, offset - start));
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(offset, 4), crc);
        offset += 4;
        return offset;
    }

    private static int ComputeSerializedRecordSize(string tableName, int payloadLength)
    {
        int tableByteCount = Encoding.UTF8.GetByteCount(tableName);
        return 8 + 8 + 1 + 4 + tableByteCount + 8 + 4 + payloadLength + 4;
    }

    private static byte[] CopyPayload(byte[]? payload)
    {
        if (payload is null || payload.Length == 0)
        {
            return Array.Empty<byte>();
        }

        byte[] copy = new byte[payload.Length];
        payload.CopyTo(copy, 0);
        return copy;
    }

    private static void ValidateAppendArguments(long transactionId, WalRecordType type, long currentTicks)
    {
        if (transactionId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(transactionId), "Transaction ID cannot be negative.");
        }
        if (!Enum.IsDefined(type))
        {
            throw new ArgumentOutOfRangeException(nameof(type), $"Invalid WAL record type: {type}.");
        }
        if (currentTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTicks), "Timestamp cannot be negative.");
        }
    }
}
