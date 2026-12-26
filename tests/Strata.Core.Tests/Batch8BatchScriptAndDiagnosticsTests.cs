using System;
using System.Collections.Generic;
using System.IO;
using Strata.Cli;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Sql;
using Xunit;

namespace Strata.Core.Tests;

public sealed class Batch8BatchScriptAndDiagnosticsTests : IDisposable
{
    private readonly string _tempDir;

    public Batch8BatchScriptAndDiagnosticsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"strata_b8_sql_{Guid.NewGuid():N}");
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
    public void SqlBatchScriptRunner_DeveDividirEExecutarScriptComStringsEComentarios()
    {
        string dbPath = Path.Combine(_tempDir, "script.strata");
        using StrataDatabase db = StrataDatabase.OpenOrCreate(dbPath);

        string script = """
            -- Criação inicial do catálogo
            CREATE TABLE notas (id INT PRIMARY KEY, texto TEXT NOT NULL);
            INSERT INTO notas VALUES (1, 'a; b; -- não dividir');
            INSERT INTO notas VALUES (2, 'segunda linha');
            SELECT texto FROM notas WHERE id = 1;
            """;

        IReadOnlyList<string> split = SqlBatchScriptRunner.SplitStatements(script);
        Assert.Equal(4, split.Count);

        SqlBatchReport report = SqlBatchScriptRunner.ExecuteScript(db, script);
        Assert.Equal(4, report.ExecutedCount);
        Assert.Equal(4, report.SucceededCount);
        Assert.Equal(0, report.FailedCount);
        Assert.Equal("a; b; -- não dividir", report.Entries[3].Result!.Rows[0][0].TextValue);
    }

    [Fact]
    public void SqlBatchScriptRunner_DevePararOuContinuarConformeModoEmErro()
    {
        string dbPath = Path.Combine(_tempDir, "script_err.strata");
        using StrataDatabase db = StrataDatabase.OpenOrCreate(dbPath);

        string script = """
            CREATE TABLE x (id INT PRIMARY KEY);
            SELECT * FROM nao_existe;
            INSERT INTO x VALUES (1);
            """;

        SqlBatchReport stopReport = SqlBatchScriptRunner.ExecuteScript(db, script, stopOnError: true);
        Assert.Equal(2, stopReport.ExecutedCount);
        Assert.Equal(1, stopReport.FailedCount);

        SqlBatchReport continueReport = SqlBatchScriptRunner.ExecuteScript(db, "SELECT * FROM nao_existe;\nINSERT INTO x VALUES (10);", stopOnError: false);
        Assert.Equal(2, continueReport.ExecutedCount);
        Assert.Equal(1, continueReport.SucceededCount);
        Assert.Equal(1, continueReport.FailedCount);
    }

    [Fact]
    public void SqlDiagnosticSuggesterEReplShortcutHandler_DeveSugerirNomesEExecutarAtalhos()
    {
        SchemaCatalog catalog = new();
        TableSchema schema = new("clientes", new[]
        {
            new ColumnDefinition("id", ColumnType.Int, IsPrimaryKey: true, IsNullable: false),
            new ColumnDefinition("telefone", ColumnType.Text, IsNullable: true)
        }, 1);
        catalog.RegisterTable(schema);

        string tableAdvice = SqlDiagnosticSuggester.BuildTableNotFoundAdvice("clientse", catalog);
        Assert.Contains("Você quis dizer 'clientes'?", tableAdvice);

        string colAdvice = SqlDiagnosticSuggester.BuildColumnNotFoundAdvice("telefne", schema);
        Assert.Contains("Você quis dizer 'telefone'?", colAdvice);

        string dbPath = Path.Combine(_tempDir, "repl_shortcuts.strata");
        using StrataDatabase db = StrataDatabase.OpenOrCreate(dbPath);
        SqlExecutor exec = new(db);
        exec.ExecuteSql("CREATE TABLE produtos (id INT PRIMARY KEY, nome TEXT NOT NULL);");
        exec.ExecuteSql("INSERT INTO produtos VALUES (1, 'Monitor');");

        using StringWriter out1 = new();
        using StringWriter err1 = new();
        Assert.True(ReplShortcutHandler.TryHandleDotCommand(".estatisticas produtos", db, out1, err1, out bool exit1));
        Assert.False(exit1);
        Assert.Contains("linhas=1", out1.ToString());

        using StringWriter out2 = new();
        using StringWriter err2 = new();
        Assert.True(ReplShortcutHandler.TryHandleDotCommand(".exportar-csv SELECT id, nome FROM produtos;", db, out2, err2, out _));
        Assert.Contains("1,Monitor", out2.ToString());

        using StringWriter out3 = new();
        using StringWriter err3 = new();
        Assert.True(ReplShortcutHandler.TryHandleDotCommand(".sair", db, out3, err3, out bool exit3));
        Assert.True(exit3);

        Assert.Equal("SELECT", SqlDiagnosticSuggester.SuggestSqlCommand("SELET"));
        Assert.Contains("STRT", SqlDiagnosticSuggester.BuildRecoveryHintForCode("ST0003"));
        Assert.Contains("ROLLBACK", SqlDiagnosticSuggester.BuildRecoveryHintForCode("ST1401"));

        using StringWriter outVer = new();
        using StringWriter errVer = new();
        Assert.True(ReplShortcutHandler.TryHandleDotCommand(".versao", db, outVer, errVer, out bool exitVer));
        Assert.False(exitVer);
        Assert.Contains("strata-sql", outVer.ToString());
    }
}
