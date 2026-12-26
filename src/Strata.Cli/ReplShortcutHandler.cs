using System;
using System.IO;
using Strata.Core.Engine;
using Strata.Core.Optimizer;
using Strata.Core.Sql;
using Strata.Core.Storage;

namespace Strata.Cli;

/// <summary>
/// Tratador de comandos de atalho, inspeção e exportação do console SQL em português do Brasil.
/// </summary>
public static class ReplShortcutHandler
{
    public static bool TryHandleDotCommand(
        string commandLine,
        StrataDatabase db,
        TextWriter output,
        TextWriter error,
        out bool shouldExit)
    {
        shouldExit = false;
        string trimmed = commandLine.Trim();
        if (!trimmed.StartsWith('.'))
        {
            return false;
        }

        string[] parts = trimmed.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        string cmd = parts[0].ToLowerInvariant();
        string arg = parts.Length > 1 ? parts[1].Trim() : string.Empty;

        switch (cmd)
        {
            case ".sair":
            case ".exit":
            case ".quit":
                output.WriteLine("Sessão encerrada.");
                shouldExit = true;
                return true;

            case ".atalhos":
            case ".ajuda":
                PrintShortcuts(output);
                return true;

            case ".validar":
                string report = DatabaseIntegrityChecker.FormatReport(DatabaseIntegrityChecker.CheckFile(db.PageCount > 0 ? GetDbPathPlaceholder(arg) : arg));
                output.WriteLine(report);
                return true;

            case ".estatisticas":
                HandleStats(db, arg, output, error);
                return true;

            case ".exportar-csv":
                HandleExportCsv(db, arg, output, error);
                return true;

            case ".versao":
                output.WriteLine("strata-sql console 0.1.0 (.NET 10)");
                return true;

            default:
                error.WriteLine($"Atalho desconhecido '{cmd}'. Digite '.atalhos' para ver os comandos suportados.");
                return true;
        }
    }

    private static string GetDbPathPlaceholder(string arg) => string.IsNullOrWhiteSpace(arg) ? string.Empty : arg;

    private static void HandleStats(StrataDatabase db, string tableName, TextWriter output, TextWriter error)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            error.WriteLine("Uso: .estatisticas <nome_tabela>");
            return;
        }
        try
        {
            TableAnalyticsSnapshot snap = StatisticsCollector.CollectForTable(db, tableName);
            output.WriteLine($"Tabela '{snap.TableName}': linhas={snap.TotalRows}, chaves_distintas={snap.DistinctPrimaryKeys}, buckets={snap.PrimaryKeyHistogram.Count}");
        }
        catch (StrataStorageException ex)
        {
            error.WriteLine($"Erro [{ex.Code}]: {ex.Message}");
        }
    }

    private static void HandleExportCsv(StrataDatabase db, string sql, TextWriter output, TextWriter error)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            error.WriteLine("Uso: .exportar-csv SELECT ... FROM <tabela>;");
            return;
        }
        try
        {
            QueryResult res = new SqlExecutor(db).ExecuteSql(sql);
            output.WriteLine(SqlResultFormatter.ToCsv(res));
        }
        catch (StrataStorageException ex)
        {
            error.WriteLine($"Erro [{ex.Code}]: {ex.Message}");
        }
    }

    public static void PrintShortcuts(TextWriter output)
    {
        output.WriteLine("Atalhos e comandos rápidos do console:");
        output.WriteLine("  .ajuda / .atalhos          Exibe este guia de atalhos");
        output.WriteLine("  .tabelas                   Lista tabelas e colunas do catálogo");
        output.WriteLine("  .estatisticas <tabela>     Exibe contagem e histograma da tabela");
        output.WriteLine("  .exportar-csv <SELECT>     Executa consulta e formata saída em CSV");
        output.WriteLine("  .versao                    Exibe versão do console SQL");
        output.WriteLine("  .sair                      Encerra o console com segurança");
    }
}
