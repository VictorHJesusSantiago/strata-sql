using System;
using System.IO;
using Strata.Cli;
using Xunit;

namespace Strata.Core.Tests;

public sealed class Batch7CliFullFlowTests : IDisposable
{
    private readonly string _tempDir;

    public Batch7CliFullFlowTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"strata_b7_cli_{Guid.NewGuid():N}");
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
    public void Cli_DemoAceite_DeveExecutarCenarioCompletoDe10MilLinhasERecuperacao()
    {
        using StringWriter output = new();
        using StringWriter error = new();

        int exit = Program.Execute(new[] { "demo-aceite" }, output, error);
        Assert.Equal(Program.ExitOk, exit);
        string text = output.ToString();
        Assert.Contains("10.000 linhas persistidas", text);
        Assert.Contains("Recuperação validada: confirmadas=1, revertidas/pendentes=1", text);
    }

    [Fact]
    public void Cli_ExecutarSqlBackupERestaurar_DevePersistirERecuperarDadosPontaAPonta()
    {
        string dbPath = Path.Combine(_tempDir, "cli_sql.strata");
        string backupDir = Path.Combine(_tempDir, "cli_bak");
        string restoredPath = Path.Combine(_tempDir, "cli_restored.strata");

        RunCliOk(new[] { "executar-sql", dbPath, "CREATE TABLE livros (id INT PRIMARY KEY, titulo TEXT NOT NULL);" });
        RunCliOk(new[] { "executar-sql", dbPath, "INSERT INTO livros VALUES (1, 'Arquitetura Limpa');" });
        RunCliOk(new[] { "executar-sql", dbPath, "INSERT INTO livros VALUES (2, 'Estruturas B+');" });

        string selOut = RunCliOk(new[] { "executar-sql", dbPath, "SELECT titulo FROM livros WHERE id = 2;" });
        Assert.Contains("Estruturas B+", selOut);

        string explainOut = RunCliOk(new[] { "executar-sql", dbPath, "EXPLAIN SELECT titulo FROM livros WHERE id = 2;" });
        Assert.Contains("IndexSeek(livros, pk=2)", explainOut);

        string bakOut = RunCliOk(new[] { "backup", dbPath, backupDir });
        Assert.Contains("Backup criado: cli_sql.strata", bakOut);

        string restOut = RunCliOk(new[] { "restaurar", backupDir, "cli_sql.strata", restoredPath });
        Assert.Contains("Banco restaurado com sucesso", restOut);

        string afterOut = RunCliOk(new[] { "executar-sql", restoredPath, "SELECT COUNT(*) FROM livros;" });
        Assert.Contains("2", afterOut);
    }

    [Fact]
    public void Cli_DeveRetornarCodigosDeSaidaPadronizadosParaErros()
    {
        using StringWriter output = new();
        using StringWriter error = new();

        int usageExit = Program.Execute(new[] { "executar-sql" }, output, error);
        Assert.Equal(Program.ExitUsageError, usageExit);
        Assert.Contains("Uso:", error.ToString());

        using StringWriter out2 = new();
        using StringWriter err2 = new();
        int unknownExit = Program.Execute(new[] { "nao-existe" }, out2, err2);
        Assert.Equal(Program.ExitUsageError, unknownExit);

        using StringWriter out3 = new();
        using StringWriter err3 = new();
        int helpExit = Program.Execute(new[] { "ajuda" }, out3, err3);
        Assert.Equal(Program.ExitOk, helpExit);
        Assert.Contains("demo-aceite", out3.ToString());
    }

    private static string RunCliOk(string[] args)
    {
        using StringWriter output = new();
        using StringWriter error = new();
        int exit = Program.Execute(args, output, error);
        Assert.True(exit == Program.ExitOk, $"Falha CLI ({string.Join(" ", args)}): {error}");
        return output.ToString();
    }

    [Fact]
    public void Cli_VersaoBackupInexistenteERestoreCorrompido_DevemRetornarErrosClaros()
    {
        string verOut = RunCliOk(new[] { "versao" });
        Assert.Contains("strata-sql", verOut);

        using StringWriter outErr = new();
        using StringWriter errErr = new();
        int missingBak = Program.Execute(new[] { "backup", Path.Combine(_tempDir, "inexistente.strata"), _tempDir }, outErr, errErr);
        Assert.Equal(Program.ExitError, missingBak);
        Assert.Contains("ST0901", errErr.ToString());

        using StringWriter outRest = new();
        using StringWriter errRest = new();
        int badRest = Program.Execute(new[] { "restaurar", _tempDir, "nao_existe.strata", Path.Combine(_tempDir, "dest.strata") }, outRest, errRest);
        Assert.Equal(Program.ExitError, badRest);
        Assert.Contains("ST0903", errRest.ToString());

        using StringWriter outHelp = new();
        using StringWriter errHelp = new();
        Assert.Equal(Program.ExitOk, Program.Execute(new[] { "--ajuda" }, outHelp, errHelp));
        Assert.Contains("restaurar", outHelp.ToString());

        using StringWriter outMissing = new();
        using StringWriter errMissing = new();
        Assert.Equal(Program.ExitUsageError, Program.Execute(new[] { "backup" }, outMissing, errMissing));
        Assert.Contains("Uso:", errMissing.ToString());
    }
}
