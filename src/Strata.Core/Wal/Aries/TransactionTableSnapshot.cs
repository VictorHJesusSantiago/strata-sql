using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Strata.Core.Storage;

namespace Strata.Core.Wal.Aries;

public enum AriesTransactionStatus : byte
{
    Running = 1,
    Committing = 2,
    Aborting = 3
}

public sealed record AriesTransactionEntry(
    long TransactionId,
    AriesTransactionStatus Status,
    long FirstLsn,
    long LastLsn,
    long UndoNextLsn,
    int OperationCount);

/// <summary>
/// Mantém a Active Transaction Table (ATT) e seus snapshots durante operação normal
/// e durante a fase Analysis do algoritmo ARIES.
/// </summary>
public sealed class TransactionTableSnapshot
{
    private sealed class MutableTransactionState
    {
        public MutableTransactionState(
            long transactionId,
            AriesTransactionStatus status,
            long firstLsn,
            long lastLsn,
            long undoNextLsn,
            int operationCount)
        {
            TransactionId = transactionId;
            Status = status;
            FirstLsn = firstLsn;
            LastLsn = lastLsn;
            UndoNextLsn = undoNextLsn;
            OperationCount = operationCount;
        }

        public long TransactionId { get; }
        public AriesTransactionStatus Status { get; set; }
        public long FirstLsn { get; set; }
        public long LastLsn { get; set; }
        public long UndoNextLsn { get; set; }
        public int OperationCount { get; set; }

        public AriesTransactionEntry ToImmutable()
        {
            return new AriesTransactionEntry(
                TransactionId,
                Status,
                FirstLsn,
                LastLsn,
                UndoNextLsn,
                OperationCount);
        }
    }

    private readonly Dictionary<long, MutableTransactionState> _transactions = new();
    private int _completedCount;

    public int Count => _transactions.Count;
    public int CompletedTransactionCount => _completedCount;
    public bool HasActiveTransactions => _transactions.Count > 0;

    public void SeedFromCheckpoint(IEnumerable<AriesTransactionEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        _transactions.Clear();

        foreach (AriesTransactionEntry entry in entries)
        {
            ValidateEntry(entry);
            if (_transactions.ContainsKey(entry.TransactionId))
            {
                throw new StrataStorageException(
                    "ST7012",
                    $"Transação duplicada {entry.TransactionId} no snapshot da Transaction Table.");
            }
            _transactions[entry.TransactionId] = new MutableTransactionState(
                entry.TransactionId,
                entry.Status,
                entry.FirstLsn,
                entry.LastLsn,
                entry.UndoNextLsn,
                entry.OperationCount);
        }
    }

    public int MergeCheckpointSnapshot(
        IEnumerable<AriesTransactionEntry> entries,
        IReadOnlySet<long>? alreadyEndedTransactionIds = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        int merged = 0;

        foreach (AriesTransactionEntry entry in entries)
        {
            ValidateEntry(entry);
            if (alreadyEndedTransactionIds is not null && alreadyEndedTransactionIds.Contains(entry.TransactionId))
            {
                continue;
            }
            if (_transactions.TryGetValue(entry.TransactionId, out MutableTransactionState? existing))
            {
                existing.FirstLsn = Math.Min(existing.FirstLsn, entry.FirstLsn);
                if (entry.LastLsn > existing.LastLsn)
                {
                    existing.LastLsn = entry.LastLsn;
                    existing.Status = entry.Status;
                    existing.UndoNextLsn = entry.UndoNextLsn;
                }
                existing.OperationCount = Math.Max(existing.OperationCount, entry.OperationCount);
            }
            else
            {
                _transactions[entry.TransactionId] = new MutableTransactionState(
                    entry.TransactionId,
                    entry.Status,
                    entry.FirstLsn,
                    entry.LastLsn,
                    entry.UndoNextLsn,
                    entry.OperationCount);
            }
            merged += 1;
        }
        return merged;
    }

    public bool ObserveLogRecord(AriesLogRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.IsCheckpointRecord)
        {
            return false;
        }
        if (record.Lsn <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(record), "Transaction log record must have positive LSN.");
        }
        if (record.TransactionId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(record), "Transaction log record must have positive TransactionId.");
        }

        switch (record.Type)
        {
            case AriesLogRecordType.Begin:
                return HandleBegin(record);
            case AriesLogRecordType.Update:
            case AriesLogRecordType.Insert:
            case AriesLogRecordType.Delete:
                return HandleMutation(record);
            case AriesLogRecordType.Clr:
                return HandleClr(record);
            case AriesLogRecordType.Commit:
                return HandleCommit(record);
            case AriesLogRecordType.Abort:
                return HandleAbort(record);
            case AriesLogRecordType.End:
                return HandleEnd(record);
            default:
                throw new StrataStorageException("ST7013", $"Tipo de registro WAL desconhecido: {record.Type}.");
        }
    }

    public int ObserveBatch(IEnumerable<AriesLogRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        int changes = 0;
        foreach (AriesLogRecord rec in records)
        {
            if (ObserveLogRecord(rec))
            {
                changes += 1;
            }
        }
        return changes;
    }

    public bool ContainsTransaction(long transactionId) =>
        transactionId > 0 && _transactions.ContainsKey(transactionId);

    public bool TryGetTransaction(long transactionId, [NotNullWhen(true)] out AriesTransactionEntry? entry)
    {
        if (transactionId > 0 && _transactions.TryGetValue(transactionId, out MutableTransactionState? state))
        {
            entry = state.ToImmutable();
            return true;
        }
        entry = null;
        return false;
    }

    public IReadOnlyList<AriesTransactionEntry> GetLoserTransactions()
    {
        return _transactions.Values
            .Where(tx => tx.Status != AriesTransactionStatus.Committing)
            .Select(tx => tx.ToImmutable())
            .OrderByDescending(tx => tx.UndoNextLsn)
            .ThenByDescending(tx => tx.LastLsn)
            .ThenBy(tx => tx.TransactionId)
            .ToList();
    }

    public IReadOnlyList<AriesTransactionEntry> GetCommittingWithoutEndTransactions()
    {
        return _transactions.Values
            .Where(tx => tx.Status == AriesTransactionStatus.Committing)
            .Select(tx => tx.ToImmutable())
            .OrderBy(tx => tx.LastLsn)
            .ThenBy(tx => tx.TransactionId)
            .ToList();
    }

    public long? GetEarliestActiveLsn()
    {
        if (_transactions.Count == 0)
        {
            return null;
        }
        long minLsn = long.MaxValue;
        foreach (MutableTransactionState state in _transactions.Values)
        {
            if (state.FirstLsn < minLsn)
            {
                minLsn = state.FirstLsn;
            }
        }
        return minLsn;
    }

    public long? GetMaxUndoNextLsn()
    {
        long maxUndo = 0L;
        foreach (MutableTransactionState state in _transactions.Values)
        {
            if (state.Status != AriesTransactionStatus.Committing && state.UndoNextLsn > maxUndo)
            {
                maxUndo = state.UndoNextLsn;
            }
        }
        return maxUndo > 0L ? maxUndo : null;
    }

    public (int Running, int Committing, int Aborting) CountByStatus()
    {
        int running = 0;
        int committing = 0;
        int aborting = 0;
        foreach (MutableTransactionState state in _transactions.Values)
        {
            switch (state.Status)
            {
                case AriesTransactionStatus.Running:
                    running += 1;
                    break;
                case AriesTransactionStatus.Committing:
                    committing += 1;
                    break;
                case AriesTransactionStatus.Aborting:
                    aborting += 1;
                    break;
            }
        }
        return (running, committing, aborting);
    }

    public IReadOnlyList<AriesTransactionEntry> TakeSnapshot()
    {
        return _transactions.Values
            .Select(tx => tx.ToImmutable())
            .OrderBy(tx => tx.TransactionId)
            .ToList();
    }

    public TransactionTableSnapshot CreateDeepCopy()
    {
        TransactionTableSnapshot copy = new();
        copy.SeedFromCheckpoint(TakeSnapshot());
        copy._completedCount = _completedCount;
        return copy;
    }

    public void Clear()
    {
        _transactions.Clear();
        _completedCount = 0;
    }

    private bool HandleBegin(AriesLogRecord record)
    {
        if (_transactions.TryGetValue(record.TransactionId, out MutableTransactionState? existing))
        {
            if (existing.FirstLsn == record.Lsn)
            {
                return false;
            }
            throw new StrataStorageException(
                "ST7001",
                $"Transação {record.TransactionId} já está ativa na Transaction Table (FirstLsn={existing.FirstLsn}).");
        }

        _transactions[record.TransactionId] = new MutableTransactionState(
            record.TransactionId,
            AriesTransactionStatus.Running,
            record.Lsn,
            record.Lsn,
            0L,
            0);
        return true;
    }

    private bool HandleMutation(AriesLogRecord record)
    {
        MutableTransactionState state = GetOrCreateImplicit(record, AriesTransactionStatus.Running);
        if (state.Status == AriesTransactionStatus.Committing)
        {
            throw new StrataStorageException(
                "ST7002",
                $"Mutação LSN {record.Lsn} registrada após COMMIT para transação {record.TransactionId}.");
        }

        state.LastLsn = Math.Max(state.LastLsn, record.Lsn);
        state.UndoNextLsn = record.Lsn;
        state.OperationCount += 1;
        return true;
    }

    private bool HandleClr(AriesLogRecord record)
    {
        MutableTransactionState state = GetOrCreateImplicit(record, AriesTransactionStatus.Aborting);
        if (state.Status == AriesTransactionStatus.Committing)
        {
            throw new StrataStorageException(
                "ST7002",
                $"CLR LSN {record.Lsn} incompatível com transação {record.TransactionId} em estado Committing.");
        }

        state.Status = AriesTransactionStatus.Aborting;
        state.LastLsn = Math.Max(state.LastLsn, record.Lsn);
        state.UndoNextLsn = record.UndoNextLsn;
        state.OperationCount += 1;
        return true;
    }

    private bool HandleCommit(AriesLogRecord record)
    {
        MutableTransactionState state = GetOrCreateImplicit(record, AriesTransactionStatus.Committing);
        if (state.Status == AriesTransactionStatus.Aborting)
        {
            throw new StrataStorageException(
                "ST7003",
                $"Transação {record.TransactionId} não pode confirmar (COMMIT) após iniciar aborto.");
        }

        state.Status = AriesTransactionStatus.Committing;
        state.LastLsn = Math.Max(state.LastLsn, record.Lsn);
        state.UndoNextLsn = 0L;
        return true;
    }

    private bool HandleAbort(AriesLogRecord record)
    {
        bool createdImplicit = !_transactions.ContainsKey(record.TransactionId);
        MutableTransactionState state = GetOrCreateImplicit(record, AriesTransactionStatus.Aborting);
        if (state.Status == AriesTransactionStatus.Committing)
        {
            throw new StrataStorageException(
                "ST7003",
                $"Transação {record.TransactionId} não pode abortar após registro de COMMIT.");
        }

        state.Status = AriesTransactionStatus.Aborting;
        state.LastLsn = Math.Max(state.LastLsn, record.Lsn);
        if (createdImplicit && state.UndoNextLsn == 0L && record.PrevLsn > 0L)
        {
            state.UndoNextLsn = record.PrevLsn;
        }
        return true;
    }

    private bool HandleEnd(AriesLogRecord record)
    {
        if (_transactions.Remove(record.TransactionId))
        {
            _completedCount += 1;
            return true;
        }
        return false;
    }

    private MutableTransactionState GetOrCreateImplicit(
        AriesLogRecord record,
        AriesTransactionStatus defaultStatus)
    {
        if (_transactions.TryGetValue(record.TransactionId, out MutableTransactionState? existing))
        {
            return existing;
        }

        MutableTransactionState created = new(
            record.TransactionId,
            defaultStatus,
            record.Lsn,
            record.Lsn,
            0L,
            0);
        _transactions[record.TransactionId] = created;
        return created;
    }

    private static void ValidateEntry(AriesTransactionEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.TransactionId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(entry), "TransactionId must be positive.");
        }
        if (entry.FirstLsn <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(entry), "FirstLsn must be positive.");
        }
        if (entry.LastLsn < entry.FirstLsn)
        {
            throw new ArgumentOutOfRangeException(nameof(entry), "LastLsn must be >= FirstLsn.");
        }
        if (entry.UndoNextLsn < 0 || entry.UndoNextLsn > entry.LastLsn)
        {
            throw new ArgumentOutOfRangeException(nameof(entry), "UndoNextLsn must be in [0..LastLsn].");
        }
        if (entry.OperationCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(entry), "OperationCount cannot be negative.");
        }
    }
}
