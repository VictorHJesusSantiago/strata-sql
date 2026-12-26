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

public sealed class Batch8SavepointWalAndIntegrityTests : IDisposable
{
    private readonly string _tempDir;

    public Batch8SavepointWalAndIntegrityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"strata_b8_sv_{Guid.NewGuid():N}");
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
    public void SavepointCoordinator_DeveReverterApenasAtePontoMarcadoELiberarPilha()
    {
        SavepointCoordinator sp = new();
        sp.RecordOperation(new WalRecord(1, 1, WalRecordType.Insert, "t", 1, Array.Empty<byte>()));
        sp.CreateSavepoint("sp1", 1);
        sp.RecordOperation(new WalRecord(2, 1, WalRecordType.Insert, "t", 2, Array.Empty<byte>()));
        sp.CreateSavepoint("sp2", 2);
        sp.RecordOperation(new WalRecord(3, 1, WalRecordType.Insert, "t", 3, Array.Empty<byte>()));

        var undoneToSp1 = sp.RollbackToSavepoint("sp1");
        Assert.Equal(2, undoneToSp1.Count);
        Assert.Equal(3L, undoneToSp1[0].Lsn);
        Assert.Equal(2L, undoneToSp1[1].Lsn);
        Assert.Equal(1, sp.TrackedOperationsCount);
        Assert.Equal(1, sp.SavepointCount);

        sp.ReleaseSavepoint("sp1");
        Assert.Equal(0, sp.SavepointCount);

        StrataStorageException exMissing = Assert.Throws<StrataStorageException>(() => sp.RollbackToSavepoint("inexistente"));
        Assert.Equal("ST1602", exMissing.Code);
    }

    [Fact]
    public void WalCompactorEDatabaseIntegrityChecker_DeveCompactarWalEValidarBanco()
    {
        string dbPath = Path.Combine(_tempDir, "integro.strata");
        string walPath = Path.Combine(_tempDir, "integro.wal");

        using (StrataDatabase db = StrataDatabase.OpenOrCreate(dbPath))
        {
            db.CreateTable("itens", new[]
            {
                new ColumnDefinition("id", ColumnType.Int, IsPrimaryKey: true, IsNullable: false),
                new ColumnDefinition("nome", ColumnType.Text, IsNullable: false)
            });
            db.InsertRow("itens", new[] { DbValue.FromInt(1), DbValue.FromText("A") });
            db.InsertRow("itens", new[] { DbValue.FromInt(2), DbValue.FromText("B") });
        }

        using (WriteAheadLog wal = WriteAheadLog.OpenOrCreate(walPath))
        {
            TransactionManager tx = new(wal);
            tx.Begin();
            tx.RecordInsert("itens", 1, new[] { DbValue.FromInt(1), DbValue.FromText("A") });
            tx.Commit();

            tx.Begin();
            tx.RecordInsert("itens", 99, new[] { DbValue.FromInt(99), DbValue.FromText("Ativa") });
        }

        WalCompactionReport compact = WalCompactor.CompactWalFile(walPath);
        Assert.Equal(5, compact.RecordsBefore);
        Assert.Equal(2, compact.RecordsAfter);
        Assert.True(compact.BytesAfter < compact.BytesBefore);

        IntegrityAuditReport audit = DatabaseIntegrityChecker.CheckFile(dbPath);
        Assert.True(audit.IsHealthy);
        Assert.Equal(1, audit.TablesVerified);
        Assert.Equal(2L, audit.LiveRowsVerified);
        Assert.Contains("ÍNTEGRO", DatabaseIntegrityChecker.FormatReport(audit));
    }

    [Fact]
    public void PageCacheWarmer_DevePreCarregarPaginasDoBancoNoBufferPool()
    {
        string dbPath = Path.Combine(_tempDir, "warm.strata");
        using (StrataDatabase db = StrataDatabase.OpenOrCreate(dbPath))
        {
            db.CreateTable("cfg", new[] { new ColumnDefinition("id", ColumnType.Int, IsPrimaryKey: true, IsNullable: false) });
            db.InsertRow("cfg", new[] { DbValue.FromInt(1) });
        }

        using PageManager pm = PageManager.OpenOrCreate(dbPath);
        SchemaCatalog catalog = SchemaCatalog.LoadFrom(pm);
        BufferPoolManager pool = new(pm, capacity: 8);

        CacheWarmupResult warm = PageCacheWarmer.WarmDatabasePages(pm, pool, catalog, maxPagesToWarm: 8);
        Assert.True(warm.PagesPreloaded >= 2);
        Assert.Equal(0, warm.PagesSkippedByCapacity);

        CacheWarmupResult rangeWarm = PageCacheWarmer.WarmSequentialRange(pm, pool, startPageId: 0, count: 2);
        Assert.Equal(2, rangeWarm.PagesPreloaded);
        Assert.Contains("página(s) carregada(s)", PageCacheWarmer.FormatWarmupSummary(rangeWarm));
        Assert.Equal(2, PageCacheWarmer.EstimateWarmupBudget(10, poolCapacity: 3, reserveRatio: 0.25));
        Assert.False(WalCompactor.HasUnfinishedTransactions(Path.Combine(_tempDir, "nao_existe.wal")));
    }
}
