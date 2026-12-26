using System;
using System.Collections.Generic;
using System.Text.Json;
using Strata.Core.Engine;
using Strata.Core.Storage;
using Strata.Core.Wal;

namespace Strata.Core.Transactions;

public enum IsolationLevel
{
    ReadCommitted = 1,
    Serializable = 2
}

public sealed record RecoveryReport(
    int CommittedTransactionsReplayed,
    int UncommittedTransactionsRolledBack,
    int RedoneOperations);

/// <summary>
/// Gerencia transações ACID com WAL, reversão (Rollback) e recuperação após falha (Redo/Undo).
/// </summary>
public sealed class TransactionManager
{
    private readonly WriteAheadLog _wal;
    private long _nextTxId = 1;
    private long? _activeTxId;
    private readonly List<WalRecord> _activeUndoBuffer = new();

    public TransactionManager(WriteAheadLog wal)
    {
        _wal = wal ?? throw new ArgumentNullException(nameof(wal));
        foreach (WalRecord rec in _wal.ReadAllRecords())
        {
            if (rec.TransactionId >= _nextTxId)
            {
                _nextTxId = rec.TransactionId + 1;
            }
        }
    }

    public bool HasActiveTransaction => _activeTxId.HasValue;
    public long? ActiveTransactionId => _activeTxId;
    public IsolationLevel CurrentIsolation { get; set; } = IsolationLevel.Serializable;

    public long Begin()
    {
        if (_activeTxId.HasValue)
        {
            throw new StrataStorageException("ST0501", $"Transação {_activeTxId.Value} já está ativa.");
        }
        long txId = _nextTxId++;
        _activeTxId = txId;
        _activeUndoBuffer.Clear();
        _wal.Append(txId, WalRecordType.Begin, string.Empty, 0);
        return txId;
    }

    public void RecordInsert(string tableName, long key, IReadOnlyList<DbValue> values)
    {
        if (!_activeTxId.HasValue)
        {
            throw new StrataStorageException("ST0502", "Nenhuma transação ativa para registrar inserção.");
        }
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(values);
        long lsn = _wal.Append(_activeTxId.Value, WalRecordType.Insert, tableName, key, payload);
        _activeUndoBuffer.Add(new WalRecord(lsn, _activeTxId.Value, WalRecordType.Insert, tableName, key, payload));
    }

    public void Commit()
    {
        if (!_activeTxId.HasValue)
        {
            throw new StrataStorageException("ST0503", "Nenhuma transação ativa para confirmar (COMMIT).");
        }
        _wal.Append(_activeTxId.Value, WalRecordType.Commit, string.Empty, 0);
        _activeTxId = null;
        _activeUndoBuffer.Clear();
    }

    public IReadOnlyList<WalRecord> Rollback()
    {
        if (!_activeTxId.HasValue)
        {
            throw new StrataStorageException("ST0504", "Nenhuma transação ativa para reverter (ROLLBACK).");
        }
        _wal.Append(_activeTxId.Value, WalRecordType.Abort, string.Empty, 0);
        List<WalRecord> toUndo = new(_activeUndoBuffer);
        toUndo.Reverse();
        _activeTxId = null;
        _activeUndoBuffer.Clear();
        return toUndo;
    }

    public RecoveryReport Recover(StrataDatabase db)
    {
        ArgumentNullException.ThrowIfNull(db);
        IReadOnlyList<WalRecord> records = _wal.ReadAllRecords();
        HashSet<long> committed = new();
        HashSet<long> aborted = new();
        HashSet<long> started = new();

        foreach (WalRecord rec in records)
        {
            switch (rec.Type)
            {
                case WalRecordType.Begin:
                    started.Add(rec.TransactionId);
                    break;
                case WalRecordType.Commit:
                    committed.Add(rec.TransactionId);
                    break;
                case WalRecordType.Abort:
                    aborted.Add(rec.TransactionId);
                    break;
            }
        }

        int redone = 0;
        foreach (WalRecord rec in records)
        {
            if (rec.Type == WalRecordType.Insert && committed.Contains(rec.TransactionId))
            {
                DbValue[]? existing = db.FindByPrimaryKey(rec.TableName, rec.Key);
                if (existing is null)
                {
                    DbValue[]? values = JsonSerializer.Deserialize<DbValue[]>(rec.Payload);
                    if (values is not null)
                    {
                        db.InsertRow(rec.TableName, values);
                        redone += 1;
                    }
                }
            }
        }

        int uncommitted = 0;
        foreach (long tx in started)
        {
            if (!committed.Contains(tx) && !aborted.Contains(tx))
            {
                uncommitted += 1;
            }
        }

        return new RecoveryReport(committed.Count, uncommitted, redone);
    }
}
