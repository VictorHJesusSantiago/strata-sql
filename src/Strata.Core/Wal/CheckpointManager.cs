using System;
using System.Collections.Generic;
using Strata.Core.Engine;
using Strata.Core.Wal;

namespace Strata.Core.Transactions;

public sealed record CheckpointSummary(
    long CheckpointLsn,
    int ActiveTransactionsAtCheckpoint,
    int FlushedPages,
    bool WalTruncated);

/// <summary>
/// Coordena checkpoints consistentes entre StrataDatabase e WriteAheadLog,
/// permitindo compactação segura do log quando não há transações em aberto.
/// </summary>
public sealed class CheckpointManager
{
    private readonly WriteAheadLog _wal;

    public CheckpointManager(WriteAheadLog wal)
    {
        _wal = wal ?? throw new ArgumentNullException(nameof(wal));
    }

    public CheckpointSummary ExecuteCheckpoint(StrataDatabase db, TransactionManager txManager, bool truncateIfClean = true)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(txManager);

        IReadOnlyList<WalRecord> before = _wal.ReadAllRecords();
        HashSet<long> activeTx = CollectUnfinishedTransactions(before);

        long lsn = _wal.Append(
            txManager.ActiveTransactionId ?? 0,
            WalRecordType.Checkpoint,
            "__checkpoint__",
            db.PageCount);

        bool truncated = false;
        if (truncateIfClean && activeTx.Count == 0 && !txManager.HasActiveTransaction)
        {
            _wal.Truncate();
            _wal.Append(0, WalRecordType.Checkpoint, "__checkpoint_clean__", db.PageCount);
            truncated = true;
        }

        return new CheckpointSummary(lsn, activeTx.Count, db.PageCount, truncated);
    }

    public static HashSet<long> CollectUnfinishedTransactions(IReadOnlyList<WalRecord> records)
    {
        HashSet<long> active = new();
        foreach (WalRecord rec in records)
        {
            if (rec.TransactionId <= 0)
            {
                continue;
            }
            switch (rec.Type)
            {
                case WalRecordType.Begin:
                    active.Add(rec.TransactionId);
                    break;
                case WalRecordType.Commit:
                case WalRecordType.Abort:
                    active.Remove(rec.TransactionId);
                    break;
            }
        }
        return active;
    }

    public long FindEarliestActiveLsn()
    {
        IReadOnlyList<WalRecord> records = _wal.ReadAllRecords();
        HashSet<long> active = CollectUnfinishedTransactions(records);
        if (active.Count == 0)
        {
            return _wal.NextLsn;
        }

        long earliest = long.MaxValue;
        foreach (WalRecord rec in records)
        {
            if (active.Contains(rec.TransactionId) && rec.Lsn < earliest)
            {
                earliest = rec.Lsn;
            }
        }
        return earliest == long.MaxValue ? _wal.NextLsn : earliest;
    }

    public bool CanSafelyTruncate()
    {
        return CollectUnfinishedTransactions(_wal.ReadAllRecords()).Count == 0;
    }

    public static string FormatCheckpointSummary(CheckpointSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        System.Text.StringBuilder sb = new();
        sb.AppendLine("=== Resumo de Checkpoint ===");
        sb.AppendLine($"LSN do Checkpoint   : {summary.CheckpointLsn}");
        sb.AppendLine($"Transações ativas   : {summary.ActiveTransactionsAtCheckpoint}");
        sb.AppendLine($"Páginas sincronizadas: {summary.FlushedPages}");
        sb.AppendLine($"WAL truncado        : {(summary.WalTruncated ? "Sim" : "Não")}");
        return sb.ToString().TrimEnd();
    }

    public static System.Collections.Generic.IReadOnlyDictionary<long, int> CountRecordsPerTransaction(IReadOnlyList<WalRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        Dictionary<long, int> counts = new();
        foreach (WalRecord rec in records)
        {
            if (rec.TransactionId > 0)
            {
                counts[rec.TransactionId] = counts.GetValueOrDefault(rec.TransactionId) + 1;
            }
        }
        return counts;
    }
}
