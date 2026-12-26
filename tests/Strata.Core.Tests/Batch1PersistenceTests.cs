using System;
using System.IO;
using Strata.Cli;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Storage;
using Xunit;

namespace Strata.Core.Tests;

public sealed class Batch1PersistenceTests : IDisposable
{
    private readonly string _tempDir;

    public Batch1PersistenceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"strata_b1_{Guid.NewGuid():N}");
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
    public void PrimeiroLote_PersistirDuasLinhasReabrirERecuperarPorChave()
    {
        string dbPath = Path.Combine(_tempDir, "clientes.strata");

        using (StrataDatabase db = StrataDatabase.OpenOrCreate(dbPath))
        {
            db.CreateTable("clientes", new[]
            {
                new ColumnDefinition("id", ColumnType.Int, IsPrimaryKey: true, IsNullable: false),
                new ColumnDefinition("nome", ColumnType.Text, IsNullable: false),
                new ColumnDefinition("ativo", ColumnType.Bool, IsNullable: false)
            });

            db.InsertRow("clientes", new[]
            {
                DbValue.FromInt(101),
                DbValue.FromText("Maria Clara"),
                DbValue.FromBool(true)
            });
            db.InsertRow("clientes", new[]
            {
                DbValue.FromInt(202),
                DbValue.FromText("João Pedro"),
                DbValue.FromBool(false)
            });
        }

        using (StrataDatabase reopened = StrataDatabase.OpenOrCreate(dbPath))
        {
            DbValue[]? row = reopened.FindByPrimaryKey("clientes", 202);
            Assert.NotNull(row);
            Assert.Equal(202L, row![0].IntValue);
            Assert.Equal("João Pedro", row[1].TextValue);
            Assert.False(row[2].BoolValue);

            DbValue[]? missing = reopened.FindByPrimaryKey("clientes", 999);
            Assert.Null(missing);
        }
    }

    [Fact]
    public void PageManager_DeveRejeitarArquivoComCabecalhoCorrompidoOuVersaoIncompativel()
    {
        string badMagicPath = Path.Combine(_tempDir, "invalido.strata");
        File.WriteAllBytes(badMagicPath, new byte[PageManager.PageSize]);
        StrataStorageException exMagic = Assert.Throws<StrataStorageException>(() => PageManager.OpenOrCreate(badMagicPath));
        Assert.Equal("ST0003", exMagic.Code);

        string badVersionPath = Path.Combine(_tempDir, "versao_errada.strata");
        using (PageManager pm = PageManager.OpenOrCreate(badVersionPath))
        {
            Assert.Equal(1, pm.PageCount);
        }

        byte[] bytes = File.ReadAllBytes(badVersionPath);
        bytes[4] = 99;
        File.WriteAllBytes(badVersionPath, bytes);
        StrataStorageException exVer = Assert.Throws<StrataStorageException>(() => PageManager.OpenOrCreate(badVersionPath));
        Assert.Equal("ST0004", exVer.Code);
    }

    [Fact]
    public void SlottedPage_DeveInserirLerEDeletarRegistrosCorretamente()
    {
        SlottedPage page = SlottedPage.InitializeNew();
        byte[] payload1 = new byte[] { 1, 2, 3, 4, 5 };
        byte[] payload2 = new byte[] { 10, 20, 30 };

        Assert.True(page.TryInsert(payload1, out int slot0));
        Assert.True(page.TryInsert(payload2, out int slot1));
        Assert.Equal(0, slot0);
        Assert.Equal(1, slot1);

        Assert.True(page.TryGetRecord(slot0, out ReadOnlySpan<byte> read0));
        Assert.Equal(payload1, read0.ToArray());

        Assert.True(page.DeleteRecord(slot0));
        Assert.False(page.TryGetRecord(slot0, out _));
        Assert.Single(page.EnumerateLiveRecords());
    }

    [Fact]
    public void Cli_DemoLote1_DeveExecutarComSucesso()
    {
        string dbPath = Path.Combine(_tempDir, "cli_demo.strata");
        using StringWriter output = new();
        using StringWriter error = new();

        int exit = Program.Execute(new[] { "demo-lote1", dbPath }, output, error);
        Assert.Equal(Program.ExitOk, exit);
        Assert.Contains("Registro id=2 recuperado: (2, Bruno)", output.ToString());
    }
}
