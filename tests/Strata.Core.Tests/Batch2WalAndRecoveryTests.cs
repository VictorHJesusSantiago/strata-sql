using System;
using System.IO;
using Strata.Core.Buffer;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Storage;
using Strata.Core.Transactions;
using Strata.Core.Wal;
using Xunit;

namespace Strata.Core.Tests;

public sealed class Batch2WalAndRecoveryTests : IDisposable
{
    private readonly string _tempDir;

    public Batch2WalAndRecoveryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"strata_b2_{Guid.NewGuid():N}");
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
    public void BufferPoolManager_DeveCachearPaginasEDespejarLruQuandoCheio()
    {
        string dbPath = Path.Combine(_tempDir, "pool.strata");
        using PageManager pm = PageManager.OpenOrCreate(dbPath);
        PageId p1 = pm.AllocatePage();
        PageId p2 = pm.AllocatePage();
        PageId p3 = pm.AllocatePage();

        BufferPoolManager pool = new(pm, capacity: 2);
        BufferFrame f1 = pool.FetchPage(p1);
        f1.Data[0] = 42;
        pool.UnpinPage(p1, isDirty: true);

        _ = pool.FetchPage(p2);
        pool.UnpinPage(p2, isDirty: false);

        // Buscar p3 força despejo LRU de p1 (suja) para o disco.
        _ = pool.FetchPage(p3);
        pool.UnpinPage(p3, isDirty: false);

        byte[] verify = new byte[PageManager.PageSize];
        pm.ReadPage(p1, verify);
        Assert.Equal(42, verify[0]);
        Assert.Equal(3, pool.CacheMisses);
    }

    [Fact]
    public void Wal_DeveIgnorarRegistroTruncadoNaCaudaEPreservarConfirmados()
    {
        string walPath = Path.Combine(_tempDir, "trunc.wal");
        using (WriteAheadLog wal = WriteAheadLog.OpenOrCreate(walPath))
        {
            wal.Append(1, WalRecordType.Begin, string.Empty, 0);
            wal.Append(1, WalRecordType.Insert, "itens", 10, new byte[] { 1, 2, 3 });
            wal.Append(1, WalRecordType.Commit, string.Empty, 0);
        }

        // Simula gravação interrompida anexando bytes parciais na cauda do WAL.
        using (FileStream fs = new(walPath, FileMode.Append, FileAccess.Write))
        {
            fs.Write(new byte[] { 20, 0, 0, 0, 99, 100 });
        }

        using WriteAheadLog reopened = WriteAheadLog.OpenOrCreate(walPath);
        var records = reopened.ReadAllRecords();
        Assert.Equal(3, records.Count);
        Assert.Equal(WalRecordType.Commit, records[2].Type);
    }

    [Fact]
    public void TransactionManager_CrashAntesEПослеCommit_DeveManterSomenteConfirmadas()
    {
        string dbPath = Path.Combine(_tempDir, "crash.strata");
        string walPath = Path.Combine(_tempDir, "crash.wal");

        using (StrataDatabase db = StrataDatabase.OpenOrCreate(dbPath))
        {
            db.CreateTable("contas", new[]
            {
                new ColumnDefinition("id", ColumnType.Int, IsPrimaryKey: true, IsNullable: false),
                new ColumnDefinition("titular", ColumnType.Text, IsNullable: false)
            });
        }

        using (WriteAheadLog wal = WriteAheadLog.OpenOrCreate(walPath))
        {
            TransactionManager txMgr = new(wal);

            // Transação 1: confirmada no WAL antes de materializar na tabela (simula crash pós-commit).
            txMgr.Begin();
            txMgr.RecordInsert("contas", 1, new[] { DbValue.FromInt(1), DbValue.FromText("Confirmado") });
            txMgr.Commit();

            // Transação 2: interrompida antes do commit (simula crash pré-commit).
            txMgr.Begin();
            txMgr.RecordInsert("contas", 2, new[] { DbValue.FromInt(2), DbValue.FromText("NaoConfirmado") });
        }

        using StrataDatabase reopened = StrataDatabase.OpenOrCreate(dbPath);
        using WriteAheadLog reopenedWal = WriteAheadLog.OpenOrCreate(walPath);
        TransactionManager recoveryMgr = new(reopenedWal);
        RecoveryReport report = recoveryMgr.Recover(reopened);

        Assert.Equal(1, report.CommittedTransactionsReplayed);
        Assert.Equal(1, report.UncommittedTransactionsRolledBack);
        Assert.Equal(1, report.RedoneOperations);
        Assert.NotNull(reopened.FindByPrimaryKey("contas", 1));
        Assert.Null(reopened.FindByPrimaryKey("contas", 2));
    }

    [Fact]
    public void TransactionManager_Rollback_DeveRegistrarAbortEDesfazerOperacoes()
    {
        string walPath = Path.Combine(_tempDir, "rollback.wal");
        using WriteAheadLog wal = WriteAheadLog.OpenOrCreate(walPath);
        TransactionManager tx = new(wal);

        tx.Begin();
        tx.RecordInsert("contas", 99, new[] { DbValue.FromInt(99), DbValue.FromText("Desfeito") });
        var undone = tx.Rollback();

        Assert.Single(undone);
        Assert.Equal(99L, undone[0].Key);
        Assert.False(tx.HasActiveTransaction);
    }
}
