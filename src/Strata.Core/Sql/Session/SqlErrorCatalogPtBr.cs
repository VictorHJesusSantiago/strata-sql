using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Strata.Core.Sql.Session
{
    public enum SqlErrorSeverity
    {
        Info,
        Warning,
        Error,
        Fatal
    }

    public sealed record SqlErrorDescriptor(
        string SqlState,
        string Category,
        SqlErrorSeverity Severity,
        string TemplatePtBr,
        string RemediationPtBr);

    public sealed record FormattedSqlError(
        string SqlState,
        string Category,
        SqlErrorSeverity Severity,
        string Message,
        string Remediation,
        IReadOnlyDictionary<string, string> Parameters);

    public sealed class SqlErrorCatalogPtBr
    {
        private static readonly Regex PlaceholderRegex = new(@"\{([a-zA-Z0-9_]+)\}", RegexOptions.Compiled);
        private static readonly Regex SqlStateRegex = new(@"^[A-Z0-9]{5}$", RegexOptions.Compiled);
        private readonly Dictionary<string, SqlErrorDescriptor> _descriptors = new(StringComparer.OrdinalIgnoreCase);

        public SqlErrorCatalogPtBr()
        {
            RegisterDefaults();
        }

        public int Count => _descriptors.Count;

        public IReadOnlyCollection<string> AllCodes =>
            _descriptors.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();

        public void Register(SqlErrorDescriptor descriptor)
        {
            ArgumentNullException.ThrowIfNull(descriptor);
            var normalizedCode = ValidateSqlState(descriptor.SqlState);
            if (string.IsNullOrWhiteSpace(descriptor.Category))
            {
                throw new ArgumentException("A categoria do erro nao pode ser vazia.", nameof(descriptor));
            }

            if (string.IsNullOrWhiteSpace(descriptor.TemplatePtBr))
            {
                throw new ArgumentException("O template da mensagem nao pode ser vazio.", nameof(descriptor));
            }

            var normalized = descriptor with { SqlState = normalizedCode };
            _descriptors[normalizedCode] = normalized;
        }

        public bool TryGet(string sqlState, out SqlErrorDescriptor? descriptor)
        {
            if (string.IsNullOrWhiteSpace(sqlState))
            {
                descriptor = null;
                return false;
            }

            return _descriptors.TryGetValue(sqlState.Trim().ToUpperInvariant(), out descriptor);
        }

        public IReadOnlyList<SqlErrorDescriptor> GetByCategory(string category)
        {
            if (string.IsNullOrWhiteSpace(category))
            {
                return Array.Empty<SqlErrorDescriptor>();
            }

            return _descriptors.Values
                .Where(d => string.Equals(d.Category, category.Trim(), StringComparison.OrdinalIgnoreCase))
                .OrderBy(d => d.SqlState, StringComparer.Ordinal)
                .ToArray();
        }

        public IReadOnlyList<SqlErrorDescriptor> GetBySeverity(SqlErrorSeverity severity)
        {
            return _descriptors.Values
                .Where(d => d.Severity == severity)
                .OrderBy(d => d.SqlState, StringComparer.Ordinal)
                .ToArray();
        }

        public IReadOnlyList<SqlErrorDescriptor> SearchByText(string query)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return Array.Empty<SqlErrorDescriptor>();
            }

            var needle = query.Trim();
            return _descriptors.Values
                .Where(d =>
                    d.TemplatePtBr.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                    d.RemediationPtBr.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                    d.Category.Contains(needle, StringComparison.OrdinalIgnoreCase))
                .OrderBy(d => d.SqlState, StringComparer.Ordinal)
                .ToArray();
        }

        public IReadOnlyList<string> ExtractPlaceholders(string template)
        {
            if (string.IsNullOrEmpty(template))
            {
                return Array.Empty<string>();
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var ordered = new List<string>();
            foreach (Match match in PlaceholderRegex.Matches(template))
            {
                var name = match.Groups[1].Value;
                if (seen.Add(name))
                {
                    ordered.Add(name);
                }
            }

            return ordered;
        }

        public FormattedSqlError Format(string sqlState, IReadOnlyDictionary<string, string>? parameters = null)
        {
            var effectiveParams = parameters is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(parameters, StringComparer.Ordinal);

            if (!TryGet(sqlState, out var descriptor) || descriptor is null)
            {
                var fallbackCode = string.IsNullOrWhiteSpace(sqlState) ? "XX000" : sqlState.Trim().ToUpperInvariant();
                var fallbackMessage = $"Erro SQL desconhecido ({fallbackCode}).";
                return new FormattedSqlError(
                    "XX000",
                    "Interno",
                    SqlErrorSeverity.Error,
                    fallbackMessage,
                    "Verifique os logs do servidor e o codigo SQLSTATE retornado.",
                    effectiveParams);
            }

            var message = PlaceholderRegex.Replace(
                descriptor.TemplatePtBr,
                match => effectiveParams.TryGetValue(match.Groups[1].Value, out var value) ? value : match.Value);

            return new FormattedSqlError(
                descriptor.SqlState,
                descriptor.Category,
                descriptor.Severity,
                message,
                descriptor.RemediationPtBr,
                effectiveParams);
        }

        public FormattedSqlError FormatStrict(string sqlState, IReadOnlyDictionary<string, string> parameters)
        {
            ArgumentNullException.ThrowIfNull(parameters);
            if (!TryGet(sqlState, out var descriptor) || descriptor is null)
            {
                throw new KeyNotFoundException($"SQLSTATE '{sqlState}' nao encontrado no catalogo pt-BR.");
            }

            var required = ExtractPlaceholders(descriptor.TemplatePtBr);
            var missing = required.Where(name => !parameters.ContainsKey(name)).ToArray();
            if (missing.Length > 0)
            {
                throw new ArgumentException(
                    $"Parametros obrigatorios ausentes para {descriptor.SqlState}: {string.Join(", ", missing)}.",
                    nameof(parameters));
            }

            return Format(descriptor.SqlState, parameters);
        }

        public string FormatDiagnosticLine(FormattedSqlError error)
        {
            ArgumentNullException.ThrowIfNull(error);
            var severityLabel = error.Severity switch
            {
                SqlErrorSeverity.Info => "INFO",
                SqlErrorSeverity.Warning => "AVISO",
                SqlErrorSeverity.Error => "ERRO",
                SqlErrorSeverity.Fatal => "FATAL",
                _ => "ERRO"
            };

            return $"[{error.SqlState}] ({severityLabel} - {error.Category}) {error.Message} | Dica: {error.Remediation}";
        }

        private static string ValidateSqlState(string sqlState)
        {
            if (string.IsNullOrWhiteSpace(sqlState))
            {
                throw new ArgumentException("O codigo SQLSTATE nao pode ser vazio.", nameof(sqlState));
            }

            var normalized = sqlState.Trim().ToUpperInvariant();
            if (!SqlStateRegex.IsMatch(normalized))
            {
                throw new ArgumentException(
                    $"Codigo SQLSTATE invalido '{sqlState}'. Deve conter exatamente 5 caracteres alfanumericos.",
                    nameof(sqlState));
            }

            return normalized;
        }

        private void RegisterDefaults()
        {
            Register(new SqlErrorDescriptor(
                "42601", "Sintaxe", SqlErrorSeverity.Error,
                "Erro de sintaxe proximo a '{token}' na linha {line}.",
                "Revise a gramatica da instrucao SQL e verifique virgulas, parenteses e palavras-chave."));
            Register(new SqlErrorDescriptor(
                "42P01", "Esquema", SqlErrorSeverity.Error,
                "A tabela ou visao '{table}' nao existe.",
                "Confirme o nome da tabela e o esquema configurado em search_path."));
            Register(new SqlErrorDescriptor(
                "42703", "Esquema", SqlErrorSeverity.Error,
                "A coluna '{column}' nao existe na tabela '{table}'.",
                "Verifique a definicao da tabela ou o alias utilizado na consulta."));
            Register(new SqlErrorDescriptor(
                "42501", "Permissao", SqlErrorSeverity.Error,
                "Permissao negada para '{role}' ao executar '{operation}' em '{object}'.",
                "Solicite ao administrador a concessao do privilegio necessario via GRANT."));
            Register(new SqlErrorDescriptor(
                "23505", "Integridade", SqlErrorSeverity.Error,
                "Violacao de chave unica na restricao '{constraint}' para a chave ({key}).",
                "Insira um valor distinto ou utilize tratamento de conflito apropriado."));
            Register(new SqlErrorDescriptor(
                "23503", "Integridade", SqlErrorSeverity.Error,
                "Violacao de chave estrangeira '{constraint}' na tabela '{table}'.",
                "Garanta que o registro referenciado exista antes de inserir ou atualizar."));
            Register(new SqlErrorDescriptor(
                "23502", "Integridade", SqlErrorSeverity.Error,
                "Valor nulo na coluna '{column}' viola a restricao NOT NULL.",
                "Forneca um valor valido ou configure um valor padrao (DEFAULT) na coluna."));
            Register(new SqlErrorDescriptor(
                "23514", "Integridade", SqlErrorSeverity.Error,
                "O registro viola a restricao CHECK '{constraint}'.",
                "Ajuste os valores informados para atender a regra de validacao."));
            Register(new SqlErrorDescriptor(
                "57014", "Sessao", SqlErrorSeverity.Error,
                "Instrucao '{statement}' cancelada por exceder o tempo limite de {limit_ms} ms.",
                "Otimize a consulta, adicione indices ou aumente statement_timeout_ms."));
            Register(new SqlErrorDescriptor(
                "53200", "Recursos", SqlErrorSeverity.Error,
                "Memoria esgotada ao executar '{statement}' (limite: {limit_bytes} bytes).",
                "Reduza o volume intermediario da consulta ou aumente a cota de memoria."));
            Register(new SqlErrorDescriptor(
                "22012", "Dados", SqlErrorSeverity.Error,
                "Divisao por zero detectada na expressao '{expression}'.",
                "Proteja o divisor com NULLIF ou expressao CASE."));
            Register(new SqlErrorDescriptor(
                "22001", "Dados", SqlErrorSeverity.Error,
                "Valor excede o comprimento maximo ({max_length}) da coluna '{column}'.",
                "Trunque a entrada ou amplie o tamanho definido para a coluna."));
            Register(new SqlErrorDescriptor(
                "22003", "Dados", SqlErrorSeverity.Error,
                "Estouro numerico ao converter ou calcular '{value}'.",
                "Utilize um tipo numerico com maior precisao ou faixa de valores."));
            Register(new SqlErrorDescriptor(
                "40001", "Concorrencia", SqlErrorSeverity.Warning,
                "Falha de serializacao na transacao '{tx}'.",
                "Repita a transacao a partir do inicio com backoff exponencial."));
            Register(new SqlErrorDescriptor(
                "40P01", "Concorrencia", SqlErrorSeverity.Error,
                "Impasse (deadlock) detectado envolvendo a tabela '{table}'.",
                "Padronize a ordem de aquisicao de bloqueios entre as transacoes."));
            Register(new SqlErrorDescriptor(
                "26000", "Sessao", SqlErrorSeverity.Error,
                "A instrucao preparada '{statement}' nao foi encontrada nesta sessao.",
                "Execute PREPARE antes de chamar EXECUTE ou verifique se houve DEALLOCATE."));
            Register(new SqlErrorDescriptor(
                "08006", "Conexao", SqlErrorSeverity.Fatal,
                "Falha de conexao com o servidor '{host}'.",
                "Verifique a disponibilidade do servidor, rede e credenciais da sessao."));
            Register(new SqlErrorDescriptor(
                "P0001", "Gatilho", SqlErrorSeverity.Error,
                "Excecao disparada pelo gatilho '{trigger}': {detail}.",
                "Revise as regras de negocio implementadas no gatilho correspondente."));
        }
    }
}
