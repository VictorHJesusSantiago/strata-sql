using System;
using System.IO;
using System.Text;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Storage;

namespace Strata.Cli;

/// <summary>
/// Interface de linha de comando (CLI) do banco relacional strata-sql em português do Brasil.
/// </summary>
public static class Program
{
    public const int ExitOk = 0;
    public const int ExitError = 1;
    public const int ExitUsageError = 2;
    public const int ExitIoError = 3;

    public static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        return Execute(args, Console.Out, Console.Error);
    }

    public static int Execute(string[] args, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        if (args.Length == 0 || args[0] is "-h" or "--help" or "--ajuda" or "ajuda")
        {
            PrintHelp(output);
            return ExitOk;
        }

        string cmd = args[0].ToLowerInvariant();
        return cmd switch
        {
            "demo-lote1" => RunBatch1Demo(args, output, error),
            "demo-aceite" => RunAcceptanceDemo(args, output, error),
            "executar-sql" => RunSqlFileOrInline(args, output, error),
            "backup" => RunBackup(args, output, error),
            "restaurar" => RunRestore(args, output, error),
            "inspecionar" => InspectDatabase(args, output, error),
            "versao" or "--version" => PrintVersion(output),
            _ => HandleUnknown(cmd, error)
        };
    }

    private static int RunSqlFileOrInline(string[] args, TextWriter output, TextWriter error)
    {
        if (args.Length < 3)
        {
            error.WriteLine("Uso: strata executar-sql <arquivo.strata> \"<SQL>\"");
            return ExitUsageError;
        }
        try
        {
            using StrataDatabase db = StrataDatabase.OpenOrCreate(args[1]);
            Strata.Core.Sql.SqlExecutor exec = new(db);
            var res = exec.ExecuteSql(args[2]);
            output.WriteLine(Strata.Core.Sql.SqlResultFormatter.ToAlignedTable(res));
            return ExitOk;
        }
        catch (StrataStorageException ex)
        {
            error.WriteLine($"[{ex.Code}] {ex.Message}");
            return ExitError;
        }
    }

    private static int RunBackup(string[] args, TextWriter output, TextWriter error)
    {
        if (args.Length < 3)
        {
            error.WriteLine("Uso: strata backup <arquivo.strata> <diretorio_destino>");
            return ExitUsageError;
        }
        try
        {
            BackupManifest manifest = ConsistentBackupManager.CreateBackup(args[1], args[2]);
            output.WriteLine($"Backup criado: {manifest.DatabaseFileName} ({manifest.DatabaseSizeBytes} bytes, SHA-256={manifest.DatabaseSha256[..12]}...).");
            return ExitOk;
        }
        catch (StrataStorageException ex)
        {
            error.WriteLine($"[{ex.Code}] {ex.Message}");
            return ExitError;
        }
    }

    private static int RunRestore(string[] args, TextWriter output, TextWriter error)
    {
        if (args.Length < 4)
        {
            error.WriteLine("Uso: strata restaurar <diretorio_backup> <nome_arquivo> <destino.strata>");
            return ExitUsageError;
        }
        try
        {
            ConsistentBackupManager.RestoreBackup(args[1], args[2], args[3]);
            output.WriteLine($"Banco restaurado com sucesso em '{args[3]}'.");
            return ExitOk;
        }
        catch (StrataStorageException ex)
        {
            error.WriteLine($"[{ex.Code}] {ex.Message}");
            return ExitError;
        }
    }

    private static int RunAcceptanceDemo(string[] args, TextWriter output, TextWriter error)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"strata_aceite_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string dbPath = Path.Combine(tempDir, "aceite.strata");
        string walPath = Path.Combine(tempDir, "aceite.wal");
        try
        {
            const int totalRows = 10_000;
            Strata.Core.Index.BPlusTreeIndex index = new(order: 32);
            var batch = new System.Collections.Generic.List<System.Collections.Generic.IReadOnlyList<DbValue>>(totalRows);
            for (int i = 1; i <= totalRows; i++)
            {
                batch.Add(new[] { DbValue.FromInt(i), DbValue.FromText($"Item-{i}") });
                index.Insert(i, new Strata.Core.Index.RecordPointer(i / 100 + 1, i % 100));
            }

            using (StrataDatabase db = StrataDatabase.OpenOrCreate(dbPath))
            {
                db.CreateTable("registros", new[]
                {
                    new ColumnDefinition("id", ColumnType.Int, IsPrimaryKey: true, IsNullable: false),
                    new ColumnDefinition("rotulo", ColumnType.Text, IsNullable: false)
                });
                db.InsertRowsBatch("registros", batch);
            }

            AssertValidIndexAndScan(dbPath, index, output);
            VerifyRollbackAndCrashRecovery(dbPath, walPath, output);
            return ExitOk;
        }
        catch (Exception ex) when (ex is StrataStorageException or IOException or InvalidOperationException)
        {
            error.WriteLine($"Falha no aceite: {ex.Message}");
            return ExitError;
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static void AssertValidIndexAndScan(string dbPath, Strata.Core.Index.BPlusTreeIndex index, TextWriter output)
    {
        using StrataDatabase db = StrataDatabase.OpenOrCreate(dbPath);
        var swIdx = System.Diagnostics.Stopwatch.StartNew();
        bool foundIdx = index.TryFind(9_950, out _, out int nodesVisited);
        swIdx.Stop();

        var swScan = System.Diagnostics.Stopwatch.StartNew();
        DbValue[]? foundScan = db.FindByPrimaryKey("registros", 9_950);
        swScan.Stop();

        if (!foundIdx || foundScan is null)
        {
            throw new InvalidOperationException("Registro 9950 não encontrado na busca comparativa.");
        }
        output.WriteLine($"10.000 linhas persistidas | Índice B+ nós={nodesVisited} ({swIdx.Elapsed.TotalMilliseconds:F3} ms) vs Varredura ({swScan.Elapsed.TotalMilliseconds:F3} ms).");
    }

    private static void VerifyRollbackAndCrashRecovery(string dbPath, string walPath, TextWriter output)
    {
        using (Strata.Core.Wal.WriteAheadLog wal = Strata.Core.Wal.WriteAheadLog.OpenOrCreate(walPath))
        {
            Strata.Core.Transactions.TransactionManager tx = new(wal);
            tx.Begin();
            tx.RecordInsert("registros", 10_001, new[] { DbValue.FromInt(10_001), DbValue.FromText("Revertido") });
            tx.Rollback();

            tx.Begin();
            tx.RecordInsert("registros", 10_002, new[] { DbValue.FromInt(10_002), DbValue.FromText("Confirmado") });
            tx.Commit();

            tx.Begin();
            tx.RecordInsert("registros", 10_003, new[] { DbValue.FromInt(10_003), DbValue.FromText("NaoConfirmadoCrash") });
        }

        using StrataDatabase reopened = StrataDatabase.OpenOrCreate(dbPath);
        using Strata.Core.Wal.WriteAheadLog reopenedWal = Strata.Core.Wal.WriteAheadLog.OpenOrCreate(walPath);
        var recovery = new Strata.Core.Transactions.TransactionManager(reopenedWal).Recover(reopened);

        if (reopened.FindByPrimaryKey("registros", 10_002) is null ||
            reopened.FindByPrimaryKey("registros", 10_001) is not null ||
            reopened.FindByPrimaryKey("registros", 10_003) is not null)
        {
            throw new InvalidOperationException("Violação de atomicidade na recuperação pós-falha.");
        }
        output.WriteLine($"Recuperação validada: confirmadas={recovery.CommittedTransactionsReplayed}, revertidas/pendentes={recovery.UncommittedTransactionsRolledBack}.");
    }

    private static int RunBatch1Demo(string[] args, TextWriter output, TextWriter error)
    {
        string dbPath = args.Length >= 2 && !string.IsNullOrWhiteSpace(args[1])
            ? args[1]
            : Path.Combine(Path.GetTempPath(), $"strata_lote1_{Guid.NewGuid():N}.strata");
        bool cleanup = args.Length < 2;

        try
        {
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }

            using (StrataDatabase db = StrataDatabase.OpenOrCreate(dbPath))
            {
                db.CreateTable("usuarios", new[]
                {
                    new ColumnDefinition("id", ColumnType.Int, IsPrimaryKey: true, IsNullable: false),
                    new ColumnDefinition("nome", ColumnType.Text, IsNullable: false)
                });
                db.InsertRow("usuarios", new[] { DbValue.FromInt(1), DbValue.FromText("Ana") });
                db.InsertRow("usuarios", new[] { DbValue.FromInt(2), DbValue.FromText("Bruno") });
            }

            using (StrataDatabase reopened = StrataDatabase.OpenOrCreate(dbPath))
            {
                DbValue[]? found = reopened.FindByPrimaryKey("usuarios", 2);
                if (found is null)
                {
                    error.WriteLine("Erro: chave 2 não encontrada após reabrir o arquivo.");
                    return ExitError;
                }
                output.WriteLine($"Banco reaberto: {dbPath}");
                output.WriteLine($"Registro id=2 recuperado: ({found[0].FormatDisplay()}, {found[1].FormatDisplay()})");
            }

            return ExitOk;
        }
        catch (StrataStorageException ex)
        {
            error.WriteLine($"[{ex.Code}] {ex.Message}");
            return ExitError;
        }
        catch (IOException ex)
        {
            error.WriteLine($"Erro de E/S: {ex.Message}");
            return ExitIoError;
        }
        finally
        {
            if (cleanup && File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    private static int InspectDatabase(string[] args, TextWriter output, TextWriter error)
    {
        if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]))
        {
            error.WriteLine("Uso: strata inspecionar <arquivo.strata>");
            return ExitUsageError;
        }
        if (!File.Exists(args[1]))
        {
            error.WriteLine($"Arquivo não encontrado: {args[1]}");
            return ExitIoError;
        }

        try
        {
            using StrataDatabase db = StrataDatabase.OpenOrCreate(args[1]);
            output.WriteLine($"Páginas alocadas: {db.PageCount}");
            output.WriteLine($"Tabelas no catálogo: {db.Catalog.Tables.Count}");
            foreach (TableSchema t in db.Catalog.Tables)
            {
                output.WriteLine($"  - {t.Name} ({t.Columns.Count} colunas, página inicial={t.FirstDataPageId})");
            }
            return ExitOk;
        }
        catch (StrataStorageException ex)
        {
            error.WriteLine($"[{ex.Code}] {ex.Message}");
            return ExitError;
        }
    }

    private static int PrintVersion(TextWriter output)
    {
        output.WriteLine("strata-sql 0.1.0 (.NET 10)");
        return ExitOk;
    }

    private static int HandleUnknown(string cmd, TextWriter error)
    {
        error.WriteLine($"Comando desconhecido: '{cmd}'. Use 'strata ajuda' para ver os comandos.");
        return ExitUsageError;
    }

    private static void PrintHelp(TextWriter output)
    {
        output.WriteLine("strata-sql — Banco de Dados Relacional Embarcado");
        output.WriteLine();
        output.WriteLine("Comandos:");
        output.WriteLine("  demo-lote1 [arquivo.strata]       Persiste 2 linhas, reabre e busca por chave");
        output.WriteLine("  demo-aceite                       Cenário de aceite (10k linhas + índice + crash)");
        output.WriteLine("  executar-sql <arq> \"<SQL>\"        Executa comando SQL e imprime tabela");
        output.WriteLine("  backup <arq> <dir>                Cria backup consistente com manifesto SHA-256");
        output.WriteLine("  restaurar <dir> <nome> <destino>  Valida e restaura backup consistente");
        output.WriteLine("  inspecionar <arquivo>             Exibe páginas e tabelas do catálogo");
        output.WriteLine("  versao                            Exibe a versão da ferramenta");
        output.WriteLine("  ajuda                             Exibe esta ajuda");
        output.WriteLine();
        output.WriteLine("Códigos de saída: 0=Sucesso, 1=Erro, 2=Uso incorreto, 3=Erro de E/S");
    }
}
