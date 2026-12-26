using System;
using System.IO;
using System.Text;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Sql;
using Strata.Core.Storage;

namespace Strata.Cli;

/// <summary>
/// Console SQL interativo em português do Brasil com ajuda contextual,
/// listagem de tabelas e exibição tabular de resultados.
/// </summary>
public static class SqlConsoleRepl
{
    public static int Run(StrataDatabase db, TextReader input, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        SqlExecutor executor = new(db);
        output.WriteLine("strata-sql Console Interativo (PT-BR). Digite '.ajuda' para comandos ou '.sair' para encerrar.");

        while (true)
        {
            output.Write("strata> ");
            string? line = input.ReadLine();
            if (line is null)
            {
                break;
            }

            string trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (trimmed is ".sair" or ".exit" or ".quit")
            {
                output.WriteLine("Sessão encerrada.");
                break;
            }

            if (trimmed is ".ajuda" or ".help")
            {
                PrintReplHelp(output);
                continue;
            }

            if (trimmed is ".tabelas" or ".tables")
            {
                PrintTables(db, output);
                continue;
            }

            try
            {
                QueryResult res = executor.ExecuteSql(trimmed);
                RenderResult(res, output);
            }
            catch (StrataStorageException ex)
            {
                error.WriteLine($"Erro [{ex.Code}]: {ex.Message}");
            }
        }

        return Program.ExitOk;
    }

    public static void RenderResult(QueryResult res, TextWriter output)
    {
        if (res.ExplainPlan is not null)
        {
            output.WriteLine(res.ExplainPlan);
            return;
        }
        if (res.Columns.Count > 0)
        {
            output.WriteLine(string.Join(" | ", res.Columns));
            output.WriteLine(new string('-', Math.Max(12, res.Columns.Count * 14)));
            foreach (DbValue[] row in res.Rows)
            {
                string[] cells = new string[row.Length];
                for (int i = 0; i < row.Length; i++)
                {
                    cells[i] = row[i].FormatDisplay();
                }
                output.WriteLine(string.Join(" | ", cells));
            }
        }
        output.WriteLine(res.Message);
    }

    private static void PrintTables(StrataDatabase db, TextWriter output)
    {
        if (db.Catalog.Tables.Count == 0)
        {
            output.WriteLine("Nenhuma tabela cadastrada.");
            return;
        }
        foreach (TableSchema t in db.Catalog.Tables)
        {
            output.WriteLine($"- {t.Name} ({t.Columns.Count} colunas)");
        }
    }

    private static void PrintReplHelp(TextWriter output)
    {
        output.WriteLine("Comandos do console:");
        output.WriteLine("  .ajuda    Exibe esta ajuda");
        output.WriteLine("  .tabelas  Lista tabelas no catálogo");
        output.WriteLine("  .sair     Encerra o console");
        output.WriteLine("Exemplos SQL:");
        output.WriteLine("  CREATE TABLE itens (id INT PRIMARY KEY, nome TEXT NOT NULL);");
        output.WriteLine("  INSERT INTO itens VALUES (1, 'Teclado');");
        output.WriteLine("  EXPLAIN SELECT nome FROM itens WHERE id = 1;");
    }
}
