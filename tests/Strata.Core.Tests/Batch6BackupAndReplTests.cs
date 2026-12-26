using System;
using System.IO;
using Strata.Cli;
using Strata.Core.Engine;
using Strata.Core.Storage;
using Xunit;

namespace Strata.Core.Tests;

public sealed class Batch6BackupAndReplTests : IDisposable
{
    private readonly string _tempDir;

    public Batch6BackupAndReplTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"strata_b6_{Guid.NewGuid():N}");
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
    public void ConsistentBackupManager_DeveCriarVerificarERestaurarBackup()
    {
        string dbPath = Path.Combine(_tempDir, "principal.strata");
        string backupDir = Path.Combine(_tempDir, "backups");
        string restoredPath = Path.Combine(_tempDir, "restaurado.strata");

        using (StrataDatabase db = StrataDatabase.OpenOrCreate(dbPath))
        {
            db.CreateTable("logs", new[]
            {
                new Strata.Core.Catalog.ColumnDefinition("id", Strata.Core.Catalog.ColumnType.Int, IsPrimaryKey: true, IsNullable: false),
                new Strata.Core.Catalog.ColumnDefinition("msg", Strata.Core.Catalog.ColumnType.Text, IsNullable: false)
            });
            db.InsertRow("logs", new[] { DbValue.FromInt(1), DbValue.FromText("ok") });
        }

        BackupManifest manifest = ConsistentBackupManager.CreateBackup(dbPath, backupDir);
        Assert.True(ConsistentBackupManager.VerifyBackup(backupDir, "principal.strata"));
        Assert.Equal("principal.strata", manifest.DatabaseFileName);

        ConsistentBackupManager.RestoreBackup(backupDir, "principal.strata", restoredPath);
        using StrataDatabase reopened = StrataDatabase.OpenOrCreate(restoredPath);
        DbValue[]? found = reopened.FindByPrimaryKey("logs", 1);
        Assert.NotNull(found);
        Assert.Equal("ok", found![1].TextValue);
    }

    [Fact]
    public void ConsistentBackupManager_DeveRecusarBackupCorrompido()
    {
        string dbPath = Path.Combine(_tempDir, "orig.strata");
        string backupDir = Path.Combine(_tempDir, "bak_bad");
        using (StrataDatabase db = StrataDatabase.OpenOrCreate(dbPath))
        {
            Assert.Equal(1, db.PageCount);
        }

        ConsistentBackupManager.CreateBackup(dbPath, backupDir);
        File.WriteAllText(Path.Combine(backupDir, "orig.strata"), "corrompido");
        Assert.False(ConsistentBackupManager.VerifyBackup(backupDir, "orig.strata"));

        StrataStorageException ex = Assert.Throws<StrataStorageException>(() =>
            ConsistentBackupManager.RestoreBackup(backupDir, "orig.strata", Path.Combine(_tempDir, "out.strata")));
        Assert.Equal("ST0903", ex.Code);
    }

    [Fact]
    public void SqlConsoleRepl_DeveExecutarComandosSqlEAjudaEmPortugues()
    {
        string dbPath = Path.Combine(_tempDir, "repl.strata");
        using StrataDatabase db = StrataDatabase.OpenOrCreate(dbPath);

        string script = """
            .ajuda
            CREATE TABLE notas (id INT PRIMARY KEY, texto TEXT NOT NULL);
            INSERT INTO notas VALUES (1, 'Lembrete');
            .tabelas
            SELECT texto FROM notas WHERE id = 1;
            .sair
            """;

        using StringReader input = new(script);
        using StringWriter output = new();
        using StringWriter error = new();

        int exit = SqlConsoleRepl.Run(db, input, output, error);
        Assert.Equal(Program.ExitOk, exit);
        string outText = output.ToString();
        Assert.Contains("Comandos do console:", outText);
        Assert.Contains("- notas (2 colunas)", outText);
        Assert.Contains("Lembrete", outText);
        Assert.Contains("Sessão encerrada.", outText);
    }

    [Fact]
    public void ConsistentBackupManager_DeveListarManifestosELimparTemporariosOrfaos()
    {
        string dbPath = Path.Combine(_tempDir, "dados_extras.strata");
        string backupDir = Path.Combine(_tempDir, "bak_lista");
        using (StrataDatabase db = StrataDatabase.OpenOrCreate(dbPath))
        {
            Assert.Equal(1, db.PageCount);
        }

        ConsistentBackupManager.CreateBackup(dbPath, backupDir);
        string orphan = Path.Combine(backupDir, "dados_extras.strata.tmp.9999");
        File.WriteAllText(orphan, "interrompido");

        Assert.Single(ConsistentBackupManager.ListManifests(backupDir));
        int cleaned = ConsistentBackupManager.CleanupOrphanTempFiles(backupDir);
        Assert.Equal(1, cleaned);
        Assert.False(File.Exists(orphan));
    }

    [Fact]
    public void SqlConsoleRepl_DeveTratarErroSqlSemEncerrarSessao()
    {
        string dbPath = Path.Combine(_tempDir, "repl_err.strata");
        using StrataDatabase db = StrataDatabase.OpenOrCreate(dbPath);

        string script = "SELECT * FROM inexistente;\n.tabelas\n.sair\n";
        using StringReader input = new(script);
        using StringWriter output = new();
        using StringWriter error = new();

        int exit = SqlConsoleRepl.Run(db, input, output, error);
        Assert.Equal(Program.ExitOk, exit);
        Assert.Contains("Erro [ST0104]", error.ToString());
        Assert.Contains("Nenhuma tabela cadastrada.", output.ToString());
    }
}
