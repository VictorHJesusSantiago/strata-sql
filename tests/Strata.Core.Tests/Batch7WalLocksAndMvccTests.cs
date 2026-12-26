using System;
using System.IO;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Storage;
using Strata.Core.Transactions;
using Strata.Core.Wal;
using Xunit;

namespace Strata.Core.Tests;

public sealed class Batch7WalLocksAndMvccTests : IDisposable
{
    private readonly string _tempDir;

    public Batch7WalLocksAndMvccTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"strata_b7_tx_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void CheckpointManagerEWalInspector_DeveExecutarCheckpointEValidarMonotonicidade()
    {
        string dbPath = Path.Combine(_tempDir, "ckpt.strata");
        string walPath = Path.Combine(_tempDir, "ckpt.wal");

        using StrataDatabase db = StrataDatabase.OpenOrCreate(dbPath);
        db.CreateTable("t", new[] { new ColumnDefinition("id", ColumnType.Int, IsPrimaryKey: true, IsNullable: false) });

        using WriteAheadLog wal = WriteAheadLog.OpenOrCreate(walPath);
        TransactionManager txMgr = new(wal);
        txMgr.Begin();
        txMgr.RecordInsert("t", 1, new[] { DbValue.FromInt(1) });
        txMgr.Commit();

        string reportBefore = WalInspector.FormatReport(wal);
        Assert.Contains("LSN monotônico     : Sim", reportBefore);
        Assert.Contains("Transações abertas : Nenhuma", reportBefore);

        CheckpointManager ckpt = new(wal);
        Assert.True(ckpt.CanSafelyTruncate());
        CheckpointSummary summary = ckpt.ExecuteCheckpoint(db, txMgr, truncateIfClean: true);
        Assert.True(summary.WalTruncated);
        Assert.Equal(0, summary.ActiveTransactionsAtCheckpoint);

        WalAuditSummary afterAudit = WalInspector.Analyze(wal);
        Assert.Equal(1, afterAudit.CheckpointCount);
    }

    [Fact]
    public void LockManager_DevePermitirLeituraCompartilhadaEDetectarDeadlockPorEspera()
    {
        LockManager locks = new();
        LockResourceId resA = new("usuarios", 1);
        LockResourceId resB = new("usuarios", 2);

        Assert.True(locks.TryAcquire(10, resA, LockMode.Shared));
        Assert.True(locks.TryAcquire(20, resA, LockMode.Shared));
        Assert.True(locks.TryAcquire(10, resB, LockMode.Exclusive));

        // T10 tenta promover A para Exclusive enquanto T20 segura A em Shared -> espera por T20.
        Assert.False(locks.TryAcquire(10, resA, LockMode.Exclusive));
        Assert.Equal(2, locks.CountLocksForTransaction(10));

        // T20 solicita B em Exclusive (segurado por T10) -> ciclo T20 -> T10 -> T20 => deadlock!
        StrataStorageException exDeadlock = Assert.Throws<StrataStorageException>(() =>
            locks.TryAcquire(20, resB, LockMode.Exclusive));
        Assert.Equal("ST1401", exDeadlock.Code);

        locks.ReleaseAll(20);
        Assert.True(locks.TryAcquire(10, resA, LockMode.Exclusive));
    }

    [Fact]
    public void MvccVersionChain_DeveIsolarSnapshotsEExecutarVacuum()
    {
        MvccVersionChain mvcc = new();
        mvcc.InsertVersion(1, creatorTxId: 10, new[] { DbValue.FromInt(1), DbValue.FromText("v1") });
        mvcc.MarkCommitted(10);

        // Transação concorrente não confirmada (T15) não é visível para leitores posteriores (T20).
        mvcc.InsertVersion(2, creatorTxId: 15, new[] { DbValue.FromInt(2), DbValue.FromText("draft") });
        Assert.Null(mvcc.ReadVisible(2, readerTxId: 20));
        Assert.NotNull(mvcc.ReadVisible(1, readerTxId: 20));

        mvcc.MarkAborted(15);
        Assert.True(mvcc.DeleteLatestVisible(1, deletingTxId: 25));
        mvcc.MarkCommitted(25);

        Assert.Null(mvcc.ReadVisible(1, readerTxId: 30));
        int cleaned = mvcc.VacuumDeadVersions(oldestActiveTxId: 30);
        Assert.Equal(2, cleaned);
    }

    [Fact]
    public void CheckpointManager_DeveFormatarResumoEContarRegistrosPorTransacao()
    {
        string walPath = Path.Combine(_tempDir, "tx_counts.wal");
        using WriteAheadLog wal = WriteAheadLog.OpenOrCreate(walPath);
        TransactionManager tx = new(wal);

        tx.Begin();
        tx.RecordInsert("a", 1, new[] { DbValue.FromInt(1) });
        tx.RecordInsert("a", 2, new[] { DbValue.FromInt(2) });
        tx.Commit();

        var counts = CheckpointManager.CountRecordsPerTransaction(wal.ReadAllRecords());
        Assert.Equal(4, counts[1]);

        CheckpointSummary fakeSummary = new(5, 0, 3, true);
        string text = CheckpointManager.FormatCheckpointSummary(fakeSummary);
        Assert.Contains("LSN do Checkpoint   : 5", text);
        Assert.Contains("WAL truncado        : Sim", text);
        Assert.Empty(WalInspector.ValidateIntegrity(wal));

        CheckpointManager localCkpt = new(wal);
        Assert.False(localCkpt.FindEarliestActiveLsn() < 1);
        Assert.True(CheckpointManager.CollectUnfinishedTransactions(wal.ReadAllRecords()).Count == 0);
    }
}
