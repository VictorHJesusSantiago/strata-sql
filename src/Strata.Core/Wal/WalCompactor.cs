using System;
using System.Collections.Generic;
using System.IO;
using Strata.Core.Storage;
using Strata.Core.Transactions;

namespace Strata.Core.Wal;

public sealed record WalCompactionReport(
    int RecordsBefore,
    int RecordsAfter,
    long BytesBefore,
    long BytesAfter,
    string CompactedWalPath);

/// <summary>
/// Compactador de WAL que reescreve atomicamente o log preservando apenas transações ainda
/// ativas ou posteriores ao último ponto de corte estável.
/// </summary>
public static class WalCompactor
{
    public static WalCompactionReport CompactWalFile(string walPath)
    {
        if (string.IsNullOrWhiteSpace(walPath) || !File.Exists(walPath))
        {
            throw new StrataStorageException("ST1701", $"Arquivo WAL '{walPath}' não encontrado para compactação.");
        }

        string fullPath = Path.GetFullPath(walPath);
        long bytesBefore = new FileInfo(fullPath).Length;
        IReadOnlyList<WalRecord> originalRecords;

        using (WriteAheadLog sourceWal = WriteAheadLog.OpenOrCreate(fullPath))
        {
            originalRecords = sourceWal.ReadAllRecords();
        }

        HashSet<long> activeTx = CheckpointManager.CollectUnfinishedTransactions(originalRecords);
        List<WalRecord> retained = new();
        foreach (WalRecord rec in originalRecords)
        {
            if (activeTx.Contains(rec.TransactionId) || rec.Type == WalRecordType.Checkpoint)
            {
                retained.Add(rec);
            }
        }

        string tempWalPath = fullPath + $".tmp.{Guid.NewGuid():N}";
        try
        {
            using (WriteAheadLog newWal = WriteAheadLog.OpenOrCreate(tempWalPath))
            {
                foreach (WalRecord rec in retained)
                {
                    newWal.Append(rec.TransactionId, rec.Type, rec.TableName, rec.Key, rec.Payload);
                }
            }

            File.Move(tempWalPath, fullPath, overwrite: true);
            long bytesAfter = new FileInfo(fullPath).Length;
            return new WalCompactionReport(originalRecords.Count, retained.Count, bytesBefore, bytesAfter, fullPath);
        }
        catch
        {
            if (File.Exists(tempWalPath))
            {
                File.Delete(tempWalPath);
            }
            throw;
        }
    }

    public static bool ShouldCompact(string walPath, long sizeThresholdBytes = 64 * 1024)
    {
        if (!File.Exists(walPath))
        {
            return false;
        }
        return new FileInfo(walPath).Length >= sizeThresholdBytes;
    }

    public static string FormatReport(WalCompactionReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        long savedBytes = Math.Max(0, report.BytesBefore - report.BytesAfter);
        return $"WAL compactado: {report.RecordsBefore}->{report.RecordsAfter} registro(s), {report.BytesBefore}->{report.BytesAfter} bytes (economia={savedBytes} bytes).";
    }

    public static int EstimateReclaimableRecords(string walPath)
    {
        if (!File.Exists(walPath))
        {
            return 0;
        }
        using WriteAheadLog wal = WriteAheadLog.OpenOrCreate(walPath);
        IReadOnlyList<WalRecord> all = wal.ReadAllRecords();
        HashSet<long> active = CheckpointManager.CollectUnfinishedTransactions(all);
        int reclaimable = 0;
        foreach (WalRecord rec in all)
        {
            if (!active.Contains(rec.TransactionId) && rec.Type != WalRecordType.Checkpoint)
            {
                reclaimable += 1;
            }
        }
        return reclaimable;
    }

    public static bool HasUnfinishedTransactions(string walPath)
    {
        if (!File.Exists(walPath))
        {
            return false;
        }
        using WriteAheadLog wal = WriteAheadLog.OpenOrCreate(walPath);
        return CheckpointManager.CollectUnfinishedTransactions(wal.ReadAllRecords()).Count > 0;
    }
}
