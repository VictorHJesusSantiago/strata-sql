using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;
using Strata.Core.Storage;

namespace Strata.Core.Catalog.MultiSchema;

public enum ViewStatus
{
    Valid = 1,
    Invalid = 2
}

public sealed record ViewDefinition(
    string QualifiedName,
    string SelectSql,
    IReadOnlyList<string> ColumnAliases,
    IReadOnlyList<string> Dependencies,
    ViewStatus Status,
    bool WithCheckOption);

public sealed record UpdatabilityReport(
    bool IsUpdatable,
    string? BaseRelation,
    string Reason);

/// <summary>
/// Gerenciador de visões SQL com extração de dependências, detecção de ciclos,
/// propagação de invalidação, expansão recursiva e análise de atualizabilidade.
/// </summary>
public sealed class ViewDefinitionManager
{
    private enum SqlTokenKind { Word, StringLiteral, Symbol, Number }
    private readonly record struct SqlToken(SqlTokenKind Kind, string Lexeme, int Start, int Length);

    private static readonly HashSet<string> ClauseBoundaries = new(StringComparer.OrdinalIgnoreCase)
    {
        "WHERE", "GROUP", "HAVING", "ORDER", "LIMIT", "UNION", "INTERSECT", "EXCEPT",
        "ON", "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "CROSS", "SET", "VALUES"
    };

    private static readonly HashSet<string> AggregateNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "COUNT", "SUM", "AVG", "MIN", "MAX"
    };

    private readonly Dictionary<string, ViewDefinition> _views = new(StringComparer.OrdinalIgnoreCase);

    public int ViewCount => _views.Count;

    public ViewDefinition CreateOrReplaceView(
        string viewName,
        string selectSql,
        IReadOnlyList<string>? columnAliases = null,
        bool replace = false,
        bool withCheckOption = false)
    {
        string normalized = NormalizeName(viewName);
        if (string.IsNullOrWhiteSpace(selectSql))
        {
            throw new StrataStorageException("ST2010", $"Consulta da visão '{normalized}' não pode ser vazia.");
        }
        List<SqlToken> tokens = TokenizeSql(selectSql);
        if (tokens.Count == 0 ||
            (!tokens[0].Lexeme.Equals("SELECT", StringComparison.OrdinalIgnoreCase) &&
             !tokens[0].Lexeme.Equals("WITH", StringComparison.OrdinalIgnoreCase)))
        {
            throw new StrataStorageException("ST2010", $"Definição da visão '{normalized}' deve iniciar com SELECT ou WITH.");
        }
        if (_views.ContainsKey(normalized) && !replace)
        {
            throw new StrataStorageException("ST2011", $"Visão '{normalized}' já existe.");
        }

        IReadOnlyList<string> dependencies = ExtractDependenciesFromTokens(tokens);
        EnsureNoDependencyCycle(normalized, dependencies);
        IReadOnlyList<string> aliases = columnAliases is null
            ? Array.Empty<string>()
            : columnAliases.Select(a => a.Trim()).Where(a => a.Length > 0).ToArray();

        ViewDefinition def = new(normalized, selectSql.Trim(), aliases, dependencies, ViewStatus.Valid, withCheckOption);
        _views[normalized] = def;
        return def;
    }

    public IReadOnlyList<string> DropView(string viewName, bool cascade = false, bool ifExists = false)
    {
        string normalized = NormalizeName(viewName);
        if (!_views.ContainsKey(normalized))
        {
            if (ifExists)
            {
                return Array.Empty<string>();
            }
            throw new StrataStorageException("ST2013", $"Visão '{normalized}' não encontrada.");
        }

        List<string> dependents = CollectTransitiveDependents(normalized);
        if (dependents.Count > 0 && !cascade)
        {
            throw new StrataStorageException(
                "ST2014",
                $"Visão '{normalized}' é referenciada por [{string.Join(", ", dependents)}]; utilize CASCADE.");
        }

        List<string> dropped = new();
        for (int i = dependents.Count - 1; i >= 0; i--)
        {
            if (_views.Remove(dependents[i]))
            {
                dropped.Add(dependents[i]);
            }
        }
        _views.Remove(normalized);
        dropped.Add(normalized);
        return dropped;
    }

    public bool TryGetView(string viewName, [NotNullWhen(true)] out ViewDefinition? view)
    {
        if (string.IsNullOrWhiteSpace(viewName))
        {
            view = null;
            return false;
        }
        return _views.TryGetValue(viewName.Trim(), out view);
    }

    public ViewDefinition GetViewOrThrow(string viewName)
    {
        string normalized = NormalizeName(viewName);
        if (!_views.TryGetValue(normalized, out ViewDefinition? view))
        {
            throw new StrataStorageException("ST2013", $"Visão '{normalized}' não encontrada.");
        }
        return view;
    }

    public IReadOnlyList<string> InvalidateDependents(string baseRelationName)
    {
        string normalized = NormalizeName(baseRelationName);
        List<string> dependents = CollectTransitiveDependents(normalized);
        foreach (string depView in dependents)
        {
            ViewDefinition current = _views[depView];
            _views[depView] = current with { Status = ViewStatus.Invalid };
        }
        return dependents;
    }

    public bool RevalidateView(string viewName, Func<string, bool> baseRelationExists)
    {
        ArgumentNullException.ThrowIfNull(baseRelationExists);
        string normalized = NormalizeName(viewName);
        if (!_views.ContainsKey(normalized))
        {
            throw new StrataStorageException("ST2013", $"Visão '{normalized}' não encontrada.");
        }
        return RevalidateRecursive(normalized, baseRelationExists, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }

    public IReadOnlyList<string> GetTopologicalOrder()
    {
        List<string> order = new(_views.Count);
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        foreach (string name in _views.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            VisitTopo(name, visited, order);
        }
        return order;
    }

    public string ExpandViewSql(string viewName, int maxDepth = 16)
    {
        if (maxDepth < 1)
        {
            throw new StrataStorageException("ST2015", "Profundidade máxima de expansão deve ser positiva.");
        }
        return ExpandRecursive(NormalizeName(viewName), new HashSet<string>(StringComparer.OrdinalIgnoreCase), 0, maxDepth);
    }

    public UpdatabilityReport CheckUpdatability(string viewName)
    {
        ViewDefinition view = GetViewOrThrow(viewName);
        if (view.Status == ViewStatus.Invalid)
        {
            return new UpdatabilityReport(false, null, "Visão está marcada como INVALID.");
        }
        List<SqlToken> tokens = TokenizeSql(view.SelectSql);
        if (tokens.Any(t => t.Kind == SqlTokenKind.Word &&
            (t.Lexeme.Equals("DISTINCT", StringComparison.OrdinalIgnoreCase) ||
             t.Lexeme.Equals("GROUP", StringComparison.OrdinalIgnoreCase) ||
             t.Lexeme.Equals("HAVING", StringComparison.OrdinalIgnoreCase) ||
             t.Lexeme.Equals("LIMIT", StringComparison.OrdinalIgnoreCase) ||
             t.Lexeme.Equals("UNION", StringComparison.OrdinalIgnoreCase) ||
             t.Lexeme.Equals("INTERSECT", StringComparison.OrdinalIgnoreCase) ||
             t.Lexeme.Equals("EXCEPT", StringComparison.OrdinalIgnoreCase) ||
             t.Lexeme.Equals("JOIN", StringComparison.OrdinalIgnoreCase) ||
             t.Lexeme.Equals("WITH", StringComparison.OrdinalIgnoreCase))))
        {
            return new UpdatabilityReport(false, null, "Visão contém DISTINCT, JOIN, agregação, conjunto ou LIMIT.");
        }
        for (int i = 0; i < tokens.Count - 1; i++)
        {
            if (tokens[i].Kind == SqlTokenKind.Word && AggregateNames.Contains(tokens[i].Lexeme) && tokens[i + 1].Lexeme == "(")
            {
                return new UpdatabilityReport(false, null, $"Visão utiliza função agregada '{tokens[i].Lexeme}'.");
            }
            if (tokens[i].Kind == SqlTokenKind.Word &&
                tokens[i].Lexeme.Equals("FROM", StringComparison.OrdinalIgnoreCase) &&
                tokens[i + 1].Lexeme == "(")
            {
                return new UpdatabilityReport(false, null, "Visão utiliza subconsulta derivada na cláusula FROM.");
            }
        }
        if (view.Dependencies.Count != 1)
        {
            return new UpdatabilityReport(false, null, $"Visão deve referenciar exatamente uma relação base (encontradas: {view.Dependencies.Count}).");
        }
        string target = view.Dependencies[0];
        if (_views.ContainsKey(target))
        {
            UpdatabilityReport inner = CheckUpdatability(target);
            return inner.IsUpdatable ? inner : new UpdatabilityReport(false, null, $"Visão base '{target}' não é atualizável: {inner.Reason}");
        }
        return new UpdatabilityReport(true, target, "Visão simples de tabela única é atualizável.");
    }

    public static IReadOnlyList<string> ExtractReferencedRelations(string selectSql)
    {
        if (string.IsNullOrWhiteSpace(selectSql))
        {
            return Array.Empty<string>();
        }
        return ExtractDependenciesFromTokens(TokenizeSql(selectSql));
    }

    private string ExpandRecursive(string viewName, HashSet<string> activeStack, int depth, int maxDepth)
    {
        if (depth > maxDepth)
        {
            throw new StrataStorageException("ST2015", $"Profundidade máxima ({maxDepth}) excedida ao expandir visão '{viewName}'.");
        }
        ViewDefinition view = GetViewOrThrow(viewName);
        if (view.Status == ViewStatus.Invalid)
        {
            throw new StrataStorageException("ST2016", $"Visão '{viewName}' está inválida e não pode ser expandida.");
        }
        if (!activeStack.Add(viewName))
        {
            throw new StrataStorageException("ST2012", $"Ciclo detectado durante expansão da visão '{viewName}'.");
        }

        try
        {
            string sql = view.SelectSql;
            List<SqlToken> tokens = TokenizeSql(sql);
            StringBuilder sb = new();
            int cursor = 0;
            bool inFromClause = false;
            for (int i = 0; i < tokens.Count; i++)
            {
                SqlToken tok = tokens[i];
                if (tok.Kind == SqlTokenKind.Word && tok.Lexeme.Equals("FROM", StringComparison.OrdinalIgnoreCase))
                {
                    inFromClause = true;
                }
                else if (tok.Kind == SqlTokenKind.Word && ClauseBoundaries.Contains(tok.Lexeme) && !tok.Lexeme.Equals("JOIN", StringComparison.OrdinalIgnoreCase))
                {
                    inFromClause = false;
                }
                else if (tok.Lexeme == ")")
                {
                    inFromClause = false;
                }

                bool expectsRelation = (tok.Kind == SqlTokenKind.Word &&
                    (tok.Lexeme.Equals("FROM", StringComparison.OrdinalIgnoreCase) ||
                     tok.Lexeme.Equals("JOIN", StringComparison.OrdinalIgnoreCase))) ||
                    (inFromClause && tok.Lexeme == ",");

                if (expectsRelation)
                {
                    int idx = i + 1;
                    if (TryReadQualifiedIdentifier(tokens, ref idx, out string relName, out int startPos, out int endPos) &&
                        _views.ContainsKey(relName))
                    {
                        sb.Append(sql, cursor, startPos - cursor);
                        string expandedInner = ExpandRecursive(relName, activeStack, depth + 1, maxDepth);
                        bool hasAlias = idx < tokens.Count &&
                            (tokens[idx].Lexeme.Equals("AS", StringComparison.OrdinalIgnoreCase) ||
                             (tokens[idx].Kind == SqlTokenKind.Word && !ClauseBoundaries.Contains(tokens[idx].Lexeme)));
                        string aliasSuffix = hasAlias ? string.Empty : $" AS {relName.Replace('.', '_')}";
                        sb.Append('(').Append(expandedInner).Append(')').Append(aliasSuffix);
                        cursor = endPos;
                        i = idx - 1;
                    }
                }
            }
            sb.Append(sql, cursor, sql.Length - cursor);
            return sb.ToString();
        }
        finally
        {
            activeStack.Remove(viewName);
        }
    }

    private bool RevalidateRecursive(string viewName, Func<string, bool> baseRelationExists, HashSet<string> visiting)
    {
        if (!_views.TryGetValue(viewName, out ViewDefinition? view) || !visiting.Add(viewName))
        {
            return false;
        }
        bool allValid = true;
        foreach (string dep in view.Dependencies)
        {
            bool depOk = _views.ContainsKey(dep)
                ? RevalidateRecursive(dep, baseRelationExists, visiting)
                : baseRelationExists(dep);
            if (!depOk)
            {
                allValid = false;
            }
        }
        visiting.Remove(viewName);
        _views[viewName] = view with { Status = allValid ? ViewStatus.Valid : ViewStatus.Invalid };
        return allValid;
    }

    private void EnsureNoDependencyCycle(string targetView, IReadOnlyList<string> newDependencies)
    {
        List<string> trail = new() { targetView };
        foreach (string dep in newDependencies)
        {
            if (string.Equals(dep, targetView, StringComparison.OrdinalIgnoreCase))
            {
                throw new StrataStorageException("ST2012", $"Dependência cíclica detectada: {targetView} -> {dep}.");
            }
            if (HasPathToTarget(dep, targetView, new HashSet<string>(StringComparer.OrdinalIgnoreCase), trail))
            {
                throw new StrataStorageException("ST2012", $"Dependência cíclica detectada: {string.Join(" -> ", trail)}.");
            }
        }
    }

    private bool HasPathToTarget(string current, string target, HashSet<string> visited, List<string> trail)
    {
        if (!_views.TryGetValue(current, out ViewDefinition? view) || !visited.Add(current))
        {
            return false;
        }
        trail.Add(current);
        foreach (string dep in view.Dependencies)
        {
            if (string.Equals(dep, target, StringComparison.OrdinalIgnoreCase))
            {
                trail.Add(dep);
                return true;
            }
            if (HasPathToTarget(dep, target, visited, trail))
            {
                return true;
            }
        }
        trail.RemoveAt(trail.Count - 1);
        return false;
    }

    private List<string> CollectTransitiveDependents(string rootRelation)
    {
        List<string> ordered = new();
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase) { rootRelation };
        Queue<string> queue = new();
        queue.Enqueue(rootRelation);
        while (queue.Count > 0)
        {
            string current = queue.Dequeue();
            foreach (ViewDefinition candidate in _views.Values.OrderBy(v => v.QualifiedName, StringComparer.OrdinalIgnoreCase))
            {
                if (candidate.Dependencies.Any(d => string.Equals(d, current, StringComparison.OrdinalIgnoreCase)) &&
                    visited.Add(candidate.QualifiedName))
                {
                    ordered.Add(candidate.QualifiedName);
                    queue.Enqueue(candidate.QualifiedName);
                }
            }
        }
        return ordered;
    }

    private void VisitTopo(string name, HashSet<string> visited, List<string> order)
    {
        if (!_views.TryGetValue(name, out ViewDefinition? view) || !visited.Add(name))
        {
            return;
        }
        foreach (string dep in view.Dependencies)
        {
            VisitTopo(dep, visited, order);
        }
        order.Add(view.QualifiedName);
    }

    private static IReadOnlyList<string> ExtractDependenciesFromTokens(List<SqlToken> tokens)
    {
        List<string> deps = new();
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Kind != SqlTokenKind.Word)
            {
                continue;
            }
            if (tokens[i].Lexeme.Equals("FROM", StringComparison.OrdinalIgnoreCase))
            {
                int idx = i + 1;
                while (idx < tokens.Count)
                {
                    if (TryReadQualifiedIdentifier(tokens, ref idx, out string rel, out _, out _) && seen.Add(rel))
                    {
                        deps.Add(rel);
                    }
                    while (idx < tokens.Count && tokens[idx].Lexeme != "," &&
                           !(tokens[idx].Kind == SqlTokenKind.Word && ClauseBoundaries.Contains(tokens[idx].Lexeme)) &&
                           tokens[idx].Lexeme != ")")
                    {
                        idx++;
                    }
                    if (idx < tokens.Count && tokens[idx].Lexeme == ",")
                    {
                        idx++;
                        continue;
                    }
                    break;
                }
                i = idx - 1;
            }
            else if (tokens[i].Lexeme.Equals("JOIN", StringComparison.OrdinalIgnoreCase))
            {
                int idx = i + 1;
                if (TryReadQualifiedIdentifier(tokens, ref idx, out string rel, out _, out _) && seen.Add(rel))
                {
                    deps.Add(rel);
                }
            }
        }
        return deps;
    }

    private static bool TryReadQualifiedIdentifier(
        List<SqlToken> tokens,
        ref int index,
        out string identifier,
        out int startPos,
        out int endPos)
    {
        identifier = string.Empty;
        startPos = 0;
        endPos = 0;
        if (index >= tokens.Count || tokens[index].Kind != SqlTokenKind.Word || ClauseBoundaries.Contains(tokens[index].Lexeme))
        {
            return false;
        }
        startPos = tokens[index].Start;
        endPos = tokens[index].Start + tokens[index].Length;
        string first = tokens[index].Lexeme;
        index++;
        if (index + 1 < tokens.Count && tokens[index].Lexeme == "." && tokens[index + 1].Kind == SqlTokenKind.Word)
        {
            endPos = tokens[index + 1].Start + tokens[index + 1].Length;
            identifier = $"{first}.{tokens[index + 1].Lexeme}";
            index += 2;
            return true;
        }
        identifier = first;
        return true;
    }

    private static List<SqlToken> TokenizeSql(string sql)
    {
        List<SqlToken> tokens = new();
        int i = 0;
        while (i < sql.Length)
        {
            char ch = sql[i];
            if (char.IsWhiteSpace(ch)) { i++; continue; }
            if (ch == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                while (i < sql.Length && sql[i] != '\n') i++;
                continue;
            }
            if (ch == '\'')
            {
                int start = i++;
                while (i < sql.Length)
                {
                    if (sql[i] == '\'' && i + 1 < sql.Length && sql[i + 1] == '\'') { i += 2; continue; }
                    if (sql[i] == '\'') { i++; break; }
                    i++;
                }
                tokens.Add(new SqlToken(SqlTokenKind.StringLiteral, sql[start..i], start, i - start));
                continue;
            }
            if (char.IsLetter(ch) || ch == '_')
            {
                int start = i++;
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_')) i++;
                tokens.Add(new SqlToken(SqlTokenKind.Word, sql[start..i], start, i - start));
                continue;
            }
            if (char.IsDigit(ch))
            {
                int start = i++;
                while (i < sql.Length && (char.IsDigit(sql[i]) || sql[i] == '.')) i++;
                tokens.Add(new SqlToken(SqlTokenKind.Number, sql[start..i], start, i - start));
                continue;
            }
            tokens.Add(new SqlToken(SqlTokenKind.Symbol, ch.ToString(), i, 1));
            i++;
        }
        return tokens;
    }

    private static string NormalizeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new StrataStorageException("ST2010", "Nome da visão não pode ser vazio.");
        }
        return name.Trim();
    }
}
