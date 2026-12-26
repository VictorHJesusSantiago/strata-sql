using System;
using System.Collections.Generic;
using System.Text;
using Strata.Core.Catalog;
using Strata.Core.Engine;

namespace Strata.Core.Storage;

public sealed record IntegrityAuditReport(
    bool IsHealthy,
    int TotalPagesScanned,
    int TablesVerified,
    long LiveRowsVerified,
    IReadOnlyList<string> Issues);

/// <summary>
/// Verificador profundo de integridade física e estrutural de arquivos .strata:
/// valida cabeçalho, catálogo, cadeias de páginas encadeadas sem ciclos e desserialização de linhas.
/// </summary>
public static class DatabaseIntegrityChecker
{
    public static IntegrityAuditReport CheckFile(string dbPath)
    {
        List<string> issues = new();
        int totalPages = 0;
        int tablesChecked = 0;
        long liveRows = 0;

        try
        {
            using PageManager pages = PageManager.OpenOrCreate(dbPath);
            totalPages = pages.PageCount;

            SchemaCatalog catalog = SchemaCatalog.LoadFrom(pages);
            if (pages.CatalogRootPage.IsValid)
            {
                if (pages.CatalogRootPage.Value >= pages.PageCount)
                {
                    issues.Add($"Página raiz de catálogo {pages.CatalogRootPage} fora dos limites ({pages.PageCount}).");
                }
            }

            foreach (TableSchema table in catalog.Tables)
            {
                tablesChecked += 1;
                HashSet<int> visited = new();
                PageId curr = new(table.FirstDataPageId);
                byte[] buffer = new byte[PageManager.PageSize];

                while (curr.IsValid)
                {
                    if (!visited.Add(curr.Value))
                    {
                        issues.Add($"Ciclo na cadeia de páginas da tabela '{table.Name}' na página {curr}.");
                        break;
                    }
                    if (curr.Value >= pages.PageCount)
                    {
                        issues.Add($"Tabela '{table.Name}' aponta para página inexistente {curr}.");
                        break;
                    }

                    pages.ReadPage(curr, buffer);
                    SlottedPage slotted = new(buffer);
                    var live = slotted.EnumerateLiveRecords();
                    foreach ((int slotIdx, byte[] data) in live)
                    {
                        try
                        {
                            DbValue[]? decoded = System.Text.Json.JsonSerializer.Deserialize<DbValue[]>(data);
                            if (decoded is null || decoded.Length != table.Columns.Count)
                            {
                                issues.Add($"Registro corrompido em '{table.Name}' p.{curr} slot {slotIdx}.");
                            }
                            else
                            {
                                liveRows += 1;
                            }
                        }
                        catch (System.Text.Json.JsonException)
                        {
                            issues.Add($"JSON inválido em '{table.Name}' p.{curr} slot {slotIdx}.");
                        }
                    }
                    curr = slotted.NextPageId;
                }
            }
        }
        catch (StrataStorageException ex)
        {
            issues.Add($"[{ex.Code}] {ex.Message}");
        }
        catch (System.IO.IOException ex)
        {
            issues.Add($"Erro de E/S: {ex.Message}");
        }

        return new IntegrityAuditReport(issues.Count == 0, totalPages, tablesChecked, liveRows, issues);
    }

    public static string FormatReport(IntegrityAuditReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        StringBuilder sb = new();
        sb.AppendLine("=== Auditoria de Integridade do Banco ===");
        sb.AppendLine($"Estado             : {(report.IsHealthy ? "ÍNTEGRO" : "COM FALHAS")}");
        sb.AppendLine($"Páginas verificadas: {report.TotalPagesScanned}");
        sb.AppendLine($"Tabelas auditadas  : {report.TablesVerified}");
        sb.AppendLine($"Registros íntegros : {report.LiveRowsVerified}");
        if (report.Issues.Count > 0)
        {
            sb.AppendLine("Ocorrências:");
            foreach (string issue in report.Issues)
            {
                sb.AppendLine($"  - {issue}");
            }
        }
        return sb.ToString().TrimEnd();
    }
}
