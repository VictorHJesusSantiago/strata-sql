using System;
using System.Collections.Generic;
using System.IO;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Index;
using Strata.Core.Sql;
using Strata.Core.Transactions;
using Strata.Core.Wal;
using Xunit;

namespace Strata.Core.Tests;

public sealed class Batch7AcceptanceE2ETests : IDisposable
{
    private readonly string _tempDir;

    public Batch7AcceptanceE2ETests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"strata_b7_e2e_{Guid.NewGuid():N}");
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
    public void AceiteCompleto_10MilLinhasBuscaIndexadaVsVarreduraRollbackECrashRecovery()
    {
        string dbPath = Path.Combine(_tempDir, "aceite_10k.strata");
        string walPath = Path.Combine(_tempDir, "aceite_10k.wal");
        string idxPath = Path.Combine(_tempDir, "aceite_10k.idx");
        const int totalRows = 10_000;

        BPlusTreeIndex index = new(order: 32);
        List<IReadOnlyList<DbValue>> batch = new(totalRows);
        for (int i = 1; i <= totalRows; i++)
        {
            batch.Add(new[]
            {
                DbValue.FromInt(i),
                DbValue.FromText($"Produto-{i:D5}"),
                DbValue.FromInt(i * 10)
            });
            index.Insert(i, new RecordPointer(i / 60 + 1, i % 60));
        }

        using (StrataDatabase db = StrataDatabase.OpenOrCreate(dbPath))
        {
            db.CreateTable("estoque", new[]
            {
                new ColumnDefinition("id", ColumnType.Int, IsPrimaryKey: true, IsNullable: false),
                new ColumnDefinition("nome", ColumnType.Text, IsNullable: false),
                new ColumnDefinition("saldo", ColumnType.Int, IsNullable: false)
            });
            db.InsertRowsBatch("estoque", batch);
        }
        index.SaveToFile(idxPath);

        using (StrataDatabase db = StrataDatabase.OpenOrCreate(dbPath))
        {
            BPlusTreeIndex loadedIdx = BPlusTreeIndex.LoadFromFile(idxPath);
            Assert.Equal(totalRows, loadedIdx.Count);
            Assert.True(loadedIdx.TryFind(7_777, out _, out int nodesVisited));
            Assert.True(nodesVisited <= 5);

            IReadOnlyList<DbValue[]> allScanned = db.ScanTable("estoque");
            Assert.Equal(totalRows, allScanned.Count);

            DbValue[]? pkRow = db.FindByPrimaryKey("estoque", 7_777);
            Assert.NotNull(pkRow);
            Assert.Equal("Produto-07777", pkRow![1].TextValue);
            Assert.Equal(77_770L, pkRow[2].IntValue);

            SqlExecutor sqlExec = new(db);
            sqlExec.ExecuteSql("UPDATE estoque SET saldo = 999 WHERE id = 7777;");
            DbValue[]? updatedRow = db.FindByPrimaryKey("estoque", 7_777);
            Assert.Equal(999L, updatedRow![2].IntValue);

            sqlExec.ExecuteSql("DELETE FROM estoque WHERE id = 1;");
            Assert.Null(db.FindByPrimaryKey("estoque", 1));
        }

        using (WriteAheadLog wal = WriteAheadLog.OpenOrCreate(walPath))
        {
            TransactionManager tx = new(wal);

            // Alteração revertida explicitamente.
            tx.Begin();
            tx.RecordInsert("estoque", 10_001, new[] { DbValue.FromInt(10_001), DbValue.FromText("Revertida"), DbValue.FromInt(10) });
            var undone = tx.Rollback();
            Assert.Single(undone);

            // Alteração confirmada antes de falha simulada.
            tx.Begin();
            tx.RecordInsert("estoque", 10_002, new[] { DbValue.FromInt(10_002), DbValue.FromText("Confirmada"), DbValue.FromInt(20) });
            tx.Commit();

            // Alteração interrompida sem COMMIT (simulação de queda de energia).
            tx.Begin();
            tx.RecordInsert("estoque", 10_003, new[] { DbValue.FromInt(10_003), DbValue.FromText("CrashSemCommit"), DbValue.FromInt(30) });
        }

        using StrataDatabase reopened = StrataDatabase.OpenOrCreate(dbPath);
        using WriteAheadLog reopenedWal = WriteAheadLog.OpenOrCreate(walPath);
        TransactionManager recoverer = new(reopenedWal);
        RecoveryReport recovery = recoverer.Recover(reopened);

        Assert.Equal(1, recovery.CommittedTransactionsReplayed);
        Assert.Equal(1, recovery.UncommittedTransactionsRolledBack);
        Assert.NotNull(reopened.FindByPrimaryKey("estoque", 10_002));
        Assert.Null(reopened.FindByPrimaryKey("estoque", 10_001));
        Assert.Null(reopened.FindByPrimaryKey("estoque", 10_003));
        Assert.Equal(999L, reopened.FindByPrimaryKey("estoque", 7_777)![2].IntValue);
    }

    [Fact]
    public void SqlExecutor_DeveSuportarAvgMinMaxUpdateEDeleteComDiagnosticos()
    {
        string dbPath = Path.Combine(_tempDir, "dml_aggs.strata");
        using StrataDatabase db = StrataDatabase.OpenOrCreate(dbPath);
        SqlExecutor exec = new(db);

        exec.ExecuteSql("CREATE TABLE notas (id INT PRIMARY KEY, valor INT NOT NULL);");
        exec.ExecuteSql("INSERT INTO notas VALUES (1, 10);");
        exec.ExecuteSql("INSERT INTO notas VALUES (2, 30);");
        exec.ExecuteSql("INSERT INTO notas VALUES (3, 50);");

        QueryResult stats = exec.ExecuteSql("SELECT MIN(valor), MAX(valor), AVG(valor) FROM notas;");
        Assert.Equal(10L, stats.Rows[0][0].IntValue);
        Assert.Equal(50L, stats.Rows[0][1].IntValue);
        Assert.Equal(30.0, stats.Rows[0][2].RealValue, 6);

        exec.ExecuteSql("DELETE FROM notas WHERE id = 2;");
        QueryResult countAfter = exec.ExecuteSql("SELECT COUNT(*) FROM notas;");
        Assert.Equal(2L, countAfter.Rows[0][0].IntValue);
    }
}
