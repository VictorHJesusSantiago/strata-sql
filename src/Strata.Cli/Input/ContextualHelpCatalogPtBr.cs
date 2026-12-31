using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Strata.Cli.Input;

public sealed record HelpTopicPtBr(
    string Id,
    string Title,
    string Category,
    string Syntax,
    string Description,
    IReadOnlyList<string> Examples,
    IReadOnlyList<string> SeeAlso);

public sealed class ContextualHelpCatalogPtBr
{
    private readonly Dictionary<string, HelpTopicPtBr> _topics = new(StringComparer.OrdinalIgnoreCase);

    public ContextualHelpCatalogPtBr(bool seedDefaults = true)
    {
        if (seedDefaults)
        {
            SeedDefaultTopics();
        }
    }

    public int Count => _topics.Count;

    public void RegisterTopic(HelpTopicPtBr topic)
    {
        ArgumentNullException.ThrowIfNull(topic);

        if (string.IsNullOrWhiteSpace(topic.Id))
        {
            throw new ArgumentException("O identificador do tópico não pode ser vazio.", nameof(topic));
        }

        if (string.IsNullOrWhiteSpace(topic.Title))
        {
            throw new ArgumentException("O título do tópico não pode ser vazio.", nameof(topic));
        }

        if (string.IsNullOrWhiteSpace(topic.Description))
        {
            throw new ArgumentException("A descrição do tópico não pode ser vazia.", nameof(topic));
        }

        _topics[NormalizeKey(topic.Id)] = topic;
    }

    public HelpTopicPtBr? GetTopic(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        string key = NormalizeKey(id);
        return _topics.TryGetValue(key, out HelpTopicPtBr? topic) ? topic : null;
    }

    public IReadOnlyList<string> GetCategories() =>
        _topics.Values
            .Select(t => t.Category)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public IReadOnlyList<HelpTopicPtBr> ListByCategory(string category)
    {
        if (string.IsNullOrWhiteSpace(category))
        {
            return Array.Empty<HelpTopicPtBr>();
        }

        string normalized = FoldAccents(category.Trim());
        return _topics.Values
            .Where(t => FoldAccents(t.Category).Equals(normalized, StringComparison.OrdinalIgnoreCase))
            .OrderBy(t => t.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public IReadOnlyList<HelpTopicPtBr> Search(string query, int maxResults = 5)
    {
        if (maxResults <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxResults), "O limite de resultados deve ser positivo.");
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            return Array.Empty<HelpTopicPtBr>();
        }

        string foldedQuery = FoldAccents(query.Trim());
        string[] terms = foldedQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        var scored = new List<(HelpTopicPtBr Topic, int Score)>();
        foreach (HelpTopicPtBr topic in _topics.Values)
        {
            int score = ScoreTopic(topic, foldedQuery, terms);
            if (score > 0)
            {
                scored.Add((topic, score));
            }
        }

        return scored
            .OrderByDescending(entry => entry.Score)
            .ThenBy(entry => entry.Topic.Id, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .Select(entry => entry.Topic)
            .ToArray();
    }

    public HelpTopicPtBr? ResolveContext(string partialInput)
    {
        if (string.IsNullOrWhiteSpace(partialInput))
        {
            return GetTopic("\\help");
        }

        string trimmed = partialInput.Trim();
        string[] tokens = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
        {
            return GetTopic("\\help");
        }

        if (tokens.Length >= 2)
        {
            string twoWord = $"{tokens[0]} {tokens[1]}";
            HelpTopicPtBr? composite = GetTopic(twoWord);
            if (composite is not null)
            {
                return composite;
            }
        }

        HelpTopicPtBr? exact = GetTopic(tokens[0]);
        if (exact is not null)
        {
            return exact;
        }

        return Search(tokens[0], maxResults: 1).FirstOrDefault();
    }

    public string FormatTopic(string id)
    {
        HelpTopicPtBr? topic = GetTopic(id);
        if (topic is null)
        {
            return FormatFallback(id);
        }

        var sb = new StringBuilder();
        sb.AppendLine($"# {topic.Title}");
        sb.AppendLine($"Categoria: {topic.Category}");
        sb.AppendLine($"Sintaxe: {topic.Syntax}");
        sb.AppendLine();
        sb.AppendLine(topic.Description);

        if (topic.Examples.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Exemplos:");
            foreach (string example in topic.Examples)
            {
                sb.Append("  ").AppendLine(example);
            }
        }

        if (topic.SeeAlso.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"Veja também: {string.Join(", ", topic.SeeAlso)}");
        }

        return sb.ToString().TrimEnd();
    }

    public string FormatFallback(string query)
    {
        IReadOnlyList<HelpTopicPtBr> suggestions = Search(query, maxResults: 3);
        var sb = new StringBuilder();
        sb.AppendLine($"Nenhum tópico de ajuda encontrado para '{query}'.");

        if (suggestions.Count > 0)
        {
            sb.AppendLine("Você quis dizer:");
            foreach (HelpTopicPtBr suggestion in suggestions)
            {
                sb.Append("  - ")
                  .Append(suggestion.Id)
                  .Append(": ")
                  .AppendLine(suggestion.Title);
            }
        }
        else
        {
            sb.AppendLine("Use \\help para listar os comandos disponíveis.");
        }

        return sb.ToString().TrimEnd();
    }

    private void SeedDefaultTopics()
    {
        RegisterTopic(new HelpTopicPtBr(
            "SELECT",
            "Consulta SELECT",
            "DQL",
            "SELECT [DISTINCT] <colunas> FROM <tabela> [WHERE <condição>] [ORDER BY <coluna>];",
            "Recupera linhas de uma ou mais tabelas com suporte a filtros, junções, agregações e ordenação.",
            ["SELECT id, nome FROM clientes WHERE ativo = true;", "SELECT COUNT(*) FROM pedidos;"],
            ["WHERE", "EXPLAIN"]));

        RegisterTopic(new HelpTopicPtBr(
            "INSERT",
            "Inserção INSERT",
            "DML",
            "INSERT INTO <tabela> (<colunas>) VALUES (<valores>);",
            "Insere um ou mais registros em uma tabela respeitando restrições de integridade.",
            ["INSERT INTO clientes (id, nome) VALUES (1, 'Ana');"],
            ["UPDATE", "DELETE"]));

        RegisterTopic(new HelpTopicPtBr(
            "UPDATE",
            "Atualização UPDATE",
            "DML",
            "UPDATE <tabela> SET <coluna> = <valor> [WHERE <condição>];",
            "Atualiza valores de registros existentes. Sempre revise a cláusula WHERE antes de executar.",
            ["UPDATE clientes SET ativo = false WHERE id = 1;"],
            ["INSERT", "DELETE", "BEGIN"]));

        RegisterTopic(new HelpTopicPtBr(
            "DELETE",
            "Exclusão DELETE",
            "DML",
            "DELETE FROM <tabela> [WHERE <condição>];",
            "Remove registros de uma tabela conforme a condição informada.",
            ["DELETE FROM sessoes WHERE expirada = true;"],
            ["UPDATE", "ROLLBACK"]));

        RegisterTopic(new HelpTopicPtBr(
            "CREATE TABLE",
            "Criação de Tabela",
            "DDL",
            "CREATE TABLE <nome> (<coluna> <tipo> [restrições], ...);",
            "Define uma nova tabela no catálogo com colunas, tipos de dados e chaves.",
            ["CREATE TABLE usuarios (id INT PRIMARY KEY, email TEXT UNIQUE);"],
            ["CREATE INDEX", "\\d"]));

        RegisterTopic(new HelpTopicPtBr(
            "CREATE INDEX",
            "Criação de Índice",
            "DDL",
            "CREATE INDEX <nome> ON <tabela> (<colunas>);",
            "Cria um índice secundário para acelerar consultas por filtro ou ordenação.",
            ["CREATE INDEX idx_usuarios_email ON usuarios (email);"],
            ["CREATE TABLE", "EXPLAIN"]));

        RegisterTopic(new HelpTopicPtBr(
            "EXPLAIN",
            "Plano de Execução",
            "Diagnóstico",
            "EXPLAIN <consulta_sql>;",
            "Exibe o plano lógico e físico estimado pelo otimizador sem executar alterações.",
            ["EXPLAIN SELECT * FROM usuarios WHERE email = 'a@b.com';"],
            ["SELECT", "CREATE INDEX"]));

        RegisterTopic(new HelpTopicPtBr(
            "BEGIN",
            "Iniciar Transação",
            "Transações",
            "BEGIN;",
            "Inicia uma transação explícita para agrupar operações atômicas.",
            ["BEGIN;", "UPDATE contas SET saldo = saldo - 100 WHERE id = 1;"],
            ["COMMIT", "ROLLBACK"]));

        RegisterTopic(new HelpTopicPtBr(
            "COMMIT",
            "Confirmar Transação",
            "Transações",
            "COMMIT;",
            "Persiste definitivamente todas as alterações realizadas na transação atual.",
            ["COMMIT;"],
            ["BEGIN", "ROLLBACK"]));

        RegisterTopic(new HelpTopicPtBr(
            "ROLLBACK",
            "Desfazer Transação",
            "Transações",
            "ROLLBACK;",
            "Reverte todas as alterações pendentes da transação atual.",
            ["ROLLBACK;"],
            ["BEGIN", "COMMIT"]));

        RegisterTopic(new HelpTopicPtBr(
            "\\help",
            "Ajuda Contextual",
            "CLI",
            "\\help [tópico]",
            "Mostra ajuda em português para comandos SQL e metacomandos do console.",
            ["\\help", "\\help SELECT", "\\help \\export"],
            ["\\dt", "\\d"]));

        RegisterTopic(new HelpTopicPtBr(
            "\\dt",
            "Listar Tabelas",
            "CLI",
            "\\dt",
            "Lista todas as tabelas disponíveis no banco de dados atual.",
            ["\\dt"],
            ["\\d", "CREATE TABLE"]));

        RegisterTopic(new HelpTopicPtBr(
            "\\d",
            "Descrever Tabela",
            "CLI",
            "\\d <tabela>",
            "Exibe colunas, tipos, chaves primárias e índices de uma tabela.",
            ["\\d usuarios"],
            ["\\dt", "CREATE TABLE"]));

        RegisterTopic(new HelpTopicPtBr(
            "\\export",
            "Exportar Resultado",
            "CLI",
            "\\export <formato> <caminho>",
            "Exporta o último resultado de consulta para CSV, JSON ou Parquet.",
            ["\\export csv saida.csv", "\\export json dados.json"],
            ["\\timing", "\\help"]));

        RegisterTopic(new HelpTopicPtBr(
            "\\timing",
            "Cronômetro de Execução",
            "CLI",
            "\\timing [on|off]",
            "Ativa ou desativa a exibição do tempo de execução de cada consulta.",
            ["\\timing on", "\\timing off"],
            ["EXPLAIN", "\\export"]));
    }

    private static int ScoreTopic(HelpTopicPtBr topic, string foldedQuery, string[] terms)
    {
        string id = FoldAccents(topic.Id);
        string title = FoldAccents(topic.Title);
        string category = FoldAccents(topic.Category);
        string description = FoldAccents(topic.Description);

        int score = 0;
        if (id.Equals(foldedQuery, StringComparison.OrdinalIgnoreCase))
        {
            score += 100;
        }
        else if (id.StartsWith(foldedQuery, StringComparison.OrdinalIgnoreCase))
        {
            score += 60;
        }

        if (title.Contains(foldedQuery, StringComparison.OrdinalIgnoreCase))
        {
            score += 40;
        }

        foreach (string term in terms)
        {
            if (id.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                score += 20;
            }

            if (title.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                score += 15;
            }

            if (category.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                score += 12;
            }

            if (description.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                score += 6;
            }
        }

        return score;
    }

    private static string NormalizeKey(string id)
    {
        string trimmed = id.Trim();
        return string.Join(' ', trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static string FoldAccents(string value)
    {
        string decomposed = value.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (char c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(c);
            }
        }

        return sb.ToString().Normalize(NormalizationForm.FormC);
    }
}
