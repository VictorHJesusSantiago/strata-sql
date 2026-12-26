using System;
using System.Collections.Generic;
using System.Text;

namespace Strata.Core.Wal;

public sealed record WalAuditSummary(
    int TotalRecords,
    int BeginCount,
    int InsertCount,
    int DeleteCount,
    int CommitCount,
    int AbortCount,
    int CheckpointCount,
    bool IsLsnStrictlyIncreasing,
    IReadOnlySet<long> OpenTransactions);

/// <summary>
/// Inspetor e auditor de registros binários do WAL: valida monotonicidade de LSN,
/// contabiliza tipos de registro e detecta transações sem encerramento.
/// </summary>
public static class WalInspector
{
    public static WalAuditSummary Analyze(WriteAheadLog wal)
    {
        ArgumentNullException.ThrowIfNull(wal);
        IReadOnlyList<WalRecord> records = wal.ReadAllRecords();
        return AnalyzeRecords(records);
    }

    public static WalAuditSummary AnalyzeRecords(IReadOnlyList<WalRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        int begins = 0;
        int inserts = 0;
        int deletes = 0;
        int commits = 0;
        int aborts = 0;
        int checkpoints = 0;
        bool monotonic = true;
        long prevLsn = -1;
        HashSet<long> openTx = new();

        foreach (WalRecord rec in records)
        {
            if (rec.Lsn <= prevLsn)
            {
                monotonic = false;
            }
            prevLsn = rec.Lsn;

            switch (rec.Type)
            {
                case WalRecordType.Begin:
                    begins += 1;
                    if (rec.TransactionId > 0) openTx.Add(rec.TransactionId);
                    break;
                case WalRecordType.Insert:
                    inserts += 1;
                    break;
                case WalRecordType.Delete:
                    deletes += 1;
                    break;
                case WalRecordType.Commit:
                    commits += 1;
                    openTx.Remove(rec.TransactionId);
                    break;
                case WalRecordType.Abort:
                    aborts += 1;
                    openTx.Remove(rec.TransactionId);
                    break;
                case WalRecordType.Checkpoint:
                    checkpoints += 1;
                    break;
            }
        }

        return new WalAuditSummary(
            records.Count,
            begins,
            inserts,
            deletes,
            commits,
            aborts,
            checkpoints,
            monotonic,
            openTx);
    }

    public static string FormatReport(WriteAheadLog wal)
    {
        WalAuditSummary summary = Analyze(wal);
        StringBuilder sb = new();
        sb.AppendLine("=== Auditoria do Write-Ahead Log (WAL) ===");
        sb.AppendLine($"Arquivo            : {wal.WalPath}");
        sb.AppendLine($"Registros válidos  : {summary.TotalRecords}");
        sb.AppendLine($"LSN monotônico     : {(summary.IsLsnStrictlyIncreasing ? "Sim" : "Não")}");
        sb.AppendLine($"Operações          : Begin={summary.BeginCount}, Insert={summary.InsertCount}, Delete={summary.DeleteCount}, Commit={summary.CommitCount}, Abort={summary.AbortCount}, Ckpt={summary.CheckpointCount}");
        sb.AppendLine(summary.OpenTransactions.Count == 0
            ? "Transações abertas : Nenhuma"
            : $"Transações abertas : {string.Join(", ", summary.OpenTransactions)}");
        return sb.ToString().TrimEnd();
    }

    public static System.Collections.Generic.IReadOnlyList<string> ValidateIntegrity(WriteAheadLog wal)
    {
        WalAuditSummary summary = Analyze(wal);
        List<string> issues = new();
        if (!summary.IsLsnStrictlyIncreasing)
        {
            issues.Add("LSN fora de ordem monotônica crescente no WAL.");
        }
        if (summary.OpenTransactions.Count > 0)
        {
            issues.Add($"Existem {summary.OpenTransactions.Count} transação(ões) sem COMMIT/ABORT.");
        }
        return issues;
    }
}
