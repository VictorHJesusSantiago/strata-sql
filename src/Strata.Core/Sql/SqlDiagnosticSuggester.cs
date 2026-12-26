using System;
using System.Collections.Generic;
using Strata.Core.Catalog;

namespace Strata.Core.Sql;

/// <summary>
/// Gerador de sugestões contextuais de recuperação em português do Brasil (distância de edição)
/// para nomes de tabelas, colunas e comandos SQL incorretos.
/// </summary>
public static class SqlDiagnosticSuggester
{
    public static string? SuggestClosestIdentifier(string input, IEnumerable<string> candidates, int maxDistance = 3)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return null;
        }
        string normalized = input.Trim();
        string? best = null;
        int bestDist = int.MaxValue;

        foreach (string candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }
            int d = LevenshteinDistance(normalized.ToLowerInvariant(), candidate.ToLowerInvariant());
            if (d <= maxDistance && d < bestDist)
            {
                bestDist = d;
                best = candidate;
            }
        }
        return best;
    }

    public static string BuildTableNotFoundAdvice(string tableName, SchemaCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        List<string> names = new(catalog.Tables.Count);
        foreach (TableSchema t in catalog.Tables)
        {
            names.Add(t.Name);
        }

        string? closest = SuggestClosestIdentifier(tableName, names);
        if (closest is not null)
        {
            return $"Tabela '{tableName}' não existe. Você quis dizer '{closest}'?";
        }
        return names.Count == 0
            ? $"Tabela '{tableName}' não existe e o catálogo ainda está vazio. Crie uma tabela com CREATE TABLE."
            : $"Tabela '{tableName}' não existe. Tabelas disponíveis: {string.Join(", ", names)}.";
    }

    public static string BuildColumnNotFoundAdvice(string columnName, TableSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        List<string> colNames = new(schema.Columns.Count);
        foreach (ColumnDefinition c in schema.Columns)
        {
            colNames.Add(c.Name);
        }

        string? closest = SuggestClosestIdentifier(columnName, colNames);
        if (closest is not null)
        {
            return $"Coluna '{columnName}' não encontrada em '{schema.Name}'. Você quis dizer '{closest}'?";
        }
        return $"Coluna '{columnName}' não encontrada em '{schema.Name}'. Colunas válidas: {string.Join(", ", colNames)}.";
    }

    public static int LevenshteinDistance(string a, string b)
    {
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;

        int[,] dp = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) dp[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) dp[0, j] = j;

        for (int i = 1; i <= a.Length; i++)
        {
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                int del = dp[i - 1, j] + 1;
                int ins = dp[i, j - 1] + 1;
                int sub = dp[i - 1, j - 1] + cost;
                dp[i, j] = Math.Min(Math.Min(del, ins), sub);
            }
        }
        return dp[a.Length, b.Length];
    }

    public static string? SuggestSqlCommand(string input)
    {
        string[] keywords = { "SELECT", "INSERT", "UPDATE", "DELETE", "CREATE", "EXPLAIN", "BEGIN", "COMMIT", "ROLLBACK" };
        return SuggestClosestIdentifier(input, keywords, maxDistance: 2);
    }

    public static string BuildRecoveryHintForCode(string errorCode) => errorCode switch
    {
        "ST0003" => "O arquivo não possui assinatura 'STRT'; confirme o caminho ou restaure um backup com 'strata restaurar'.",
        "ST0004" => "Versão do formato em disco incompatível; utilize um arquivo compatível com v1.",
        "ST0005" => "Checksum do cabeçalho inválido; recupere o banco a partir do backup mais recente.",
        "ST1003" => "Valor duplicado em coluna PRIMARY KEY ou UNIQUE; escolha outro identificador.",
        "ST1401" => "Deadlock detectado entre transações; reverta uma delas com ROLLBACK e tente novamente.",
        "ST0715" => "Expressão SQL incompleta; verifique operadores, aspas simples ou parênteses pendentes.",
        "ST0202" => "Coluna marcada como NOT NULL recebeu valor NULL; informe um valor válido ou remova a restrição.",
        "ST0801" => "Comando SQL ainda não suportado no executor atual; utilize CREATE, INSERT, SELECT, UPDATE, DELETE ou EXPLAIN.",
        "ST0903" => "Backup corrompido ou incompatível; valide a integridade com 'strata inspecionar'.",
        _ => "Consulte 'strata ajuda' ou execute '.ajuda' no console para ver exemplos válidos."
    };

    public static bool IsTransientErrorCode(string errorCode) => errorCode is "ST1401" or "ST1402";
}
