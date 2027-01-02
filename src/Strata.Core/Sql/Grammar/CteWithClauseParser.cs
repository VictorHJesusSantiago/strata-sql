using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Core.Sql.Grammar;

public enum CteMaterialization
{
    Default,
    Materialized,
    NotMaterialized
}

public sealed record CteDefinition(
    string Name,
    IReadOnlyList<string> Columns,
    string Query,
    CteMaterialization Materialization,
    bool IsRecursiveClause)
{
    public string ToSql()
    {
        var sb = new StringBuilder(Name);
        if (Columns.Count > 0)
        {
            sb.Append(" (").Append(string.Join(", ", Columns)).Append(')');
        }

        sb.Append(" AS ");
        if (Materialization == CteMaterialization.Materialized)
        {
            sb.Append("MATERIALIZED ");
        }
        else if (Materialization == CteMaterialization.NotMaterialized)
        {
            sb.Append("NOT MATERIALIZED ");
        }

        sb.Append('(').Append(Query).Append(')');
        return sb.ToString();
    }
}

public sealed record WithClauseResult(bool IsRecursive, IReadOnlyList<CteDefinition> Ctes, string MainQuery)
{
    public string ToSql()
    {
        string prefix = IsRecursive ? "WITH RECURSIVE " : "WITH ";
        return prefix + string.Join(", ", Ctes.Select(c => c.ToSql())) + " " + MainQuery;
    }
}

public static class CteWithClauseParser
{
    public static bool TryParse(string sql, out WithClauseResult? result)
    {
        result = null;
        if (string.IsNullOrWhiteSpace(sql))
        {
            return false;
        }

        try
        {
            result = Parse(sql);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static WithClauseResult Parse(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            throw new FormatException("WITH clause cannot be empty.");
        }

        int pos = SkipTrivia(sql, 0);
        if (!ConsumeKeyword(sql, ref pos, "WITH"))
        {
            throw new FormatException("SQL statement must start with WITH keyword.");
        }

        pos = SkipTrivia(sql, pos);
        bool isRecursive = ConsumeKeyword(sql, ref pos, "RECURSIVE");
        var ctes = new List<CteDefinition>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (true)
        {
            pos = SkipTrivia(sql, pos);
            string name = ReadIdentifier(sql, ref pos);
            if (name.Length == 0)
            {
                throw new FormatException("Expected CTE name.");
            }

            if (!names.Add(name))
            {
                throw new FormatException($"Duplicate CTE name '{name}'.");
            }

            pos = SkipTrivia(sql, pos);
            IReadOnlyList<string> columns = Array.Empty<string>();
            if (pos < sql.Length && sql[pos] == '(')
            {
                int colClose = FindMatchingParen(sql, pos);
                if (colClose < 0)
                {
                    throw new FormatException($"Unclosed column list for CTE '{name}'.");
                }

                string colText = sql[(pos + 1)..colClose].Trim();
                if (colText.Length == 0)
                {
                    throw new FormatException($"Empty column list for CTE '{name}'.");
                }

                columns = colText.Split(',', StringSplitOptions.TrimEntries)
                    .Select(c => c.Length > 0 ? c : throw new FormatException($"Empty column name in CTE '{name}'."))
                    .ToList();
                pos = SkipTrivia(sql, colClose + 1);
            }

            if (!ConsumeKeyword(sql, ref pos, "AS"))
            {
                throw new FormatException($"Expected AS keyword for CTE '{name}'.");
            }

            pos = SkipTrivia(sql, pos);
            CteMaterialization mat = CteMaterialization.Default;
            if (ConsumeKeyword(sql, ref pos, "NOT"))
            {
                pos = SkipTrivia(sql, pos);
                if (!ConsumeKeyword(sql, ref pos, "MATERIALIZED"))
                {
                    throw new FormatException($"Expected MATERIALIZED after NOT for CTE '{name}'.");
                }

                mat = CteMaterialization.NotMaterialized;
                pos = SkipTrivia(sql, pos);
            }
            else if (ConsumeKeyword(sql, ref pos, "MATERIALIZED"))
            {
                mat = CteMaterialization.Materialized;
                pos = SkipTrivia(sql, pos);
            }

            if (pos >= sql.Length || sql[pos] != '(')
            {
                throw new FormatException($"Expected '(' to start query body for CTE '{name}'.");
            }

            int queryClose = FindMatchingParen(sql, pos);
            if (queryClose < 0)
            {
                throw new FormatException($"Unclosed query body for CTE '{name}'.");
            }

            string query = sql[(pos + 1)..queryClose].Trim();
            if (query.Length == 0)
            {
                throw new FormatException($"CTE '{name}' query body cannot be empty.");
            }

            ctes.Add(new CteDefinition(name, columns, query, mat, isRecursive));
            pos = SkipTrivia(sql, queryClose + 1);

            if (pos < sql.Length && sql[pos] == ',')
            {
                pos++;
                continue;
            }

            break;
        }

        string mainQuery = sql[pos..].Trim();
        if (mainQuery.Length == 0)
        {
            throw new FormatException("WITH clause is missing the main query.");
        }

        return new WithClauseResult(isRecursive, ctes, mainQuery);
    }

    public static IReadOnlyDictionary<string, IReadOnlyList<string>> DetectDependencies(WithClauseResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var allNames = result.Ctes.Select(c => c.Name).ToList();
        var deps = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (CteDefinition cte in result.Ctes)
        {
            var found = new List<string>();
            foreach (string candidate in allNames)
            {
                if (ContainsIdentifierOutsideStrings(cte.Query, candidate))
                {
                    found.Add(candidate);
                }
            }

            deps[cte.Name] = found;
        }

        return deps;
    }

    public static IReadOnlyList<string> GetTopologicalOrder(WithClauseResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        IReadOnlyDictionary<string, IReadOnlyList<string>> deps = DetectDependencies(result);
        var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>(result.Ctes.Count);

        void Visit(string name)
        {
            state[name] = 1;
            foreach (string dep in deps[name])
            {
                if (string.Equals(dep, name, StringComparison.OrdinalIgnoreCase))
                {
                    if (!result.IsRecursive)
                    {
                        throw new FormatException($"CTE '{name}' references itself without WITH RECURSIVE.");
                    }

                    continue;
                }

                int depState = state.GetValueOrDefault(dep, 0);
                if (depState == 1)
                {
                    throw new FormatException($"Circular CTE dependency detected involving '{name}' and '{dep}'.");
                }

                if (depState == 0)
                {
                    Visit(dep);
                }
            }

            state[name] = 2;
            order.Add(name);
        }

        foreach (CteDefinition cte in result.Ctes)
        {
            if (state.GetValueOrDefault(cte.Name, 0) == 0)
            {
                Visit(cte.Name);
            }
        }

        return order;
    }

    private static bool ContainsIdentifierOutsideStrings(string sql, string identifier)
    {
        bool inSingle = false;
        for (int i = 0; i <= sql.Length - identifier.Length; i++)
        {
            char c = sql[i];
            if (inSingle)
            {
                if (c == '\'' && i + 1 < sql.Length && sql[i + 1] == '\'')
                {
                    i++;
                }
                else if (c == '\'')
                {
                    inSingle = false;
                }

                continue;
            }

            if (c == '\'')
            {
                inSingle = true;
                continue;
            }

            if ((i == 0 || !IsIdentChar(sql[i - 1])) &&
                (i + identifier.Length == sql.Length || !IsIdentChar(sql[i + identifier.Length])) &&
                string.Compare(sql, i, identifier, 0, identifier.Length, StringComparison.OrdinalIgnoreCase) == 0)
            {
                return true;
            }
        }

        return false;
    }

    private static int SkipTrivia(string sql, int pos)
    {
        while (pos < sql.Length)
        {
            if (char.IsWhiteSpace(sql[pos]))
            {
                pos++;
            }
            else if (pos + 1 < sql.Length && sql[pos] == '-' && sql[pos + 1] == '-')
            {
                pos += 2;
                while (pos < sql.Length && sql[pos] != '\n')
                {
                    pos++;
                }
            }
            else if (pos + 1 < sql.Length && sql[pos] == '/' && sql[pos + 1] == '*')
            {
                pos += 2;
                int close = sql.IndexOf("*/", pos, StringComparison.Ordinal);
                if (close < 0)
                {
                    throw new FormatException("Unterminated block comment in WITH clause.");
                }

                pos = close + 2;
            }
            else
            {
                break;
            }
        }

        return pos;
    }

    private static bool ConsumeKeyword(string sql, ref int pos, string keyword)
    {
        if (pos + keyword.Length > sql.Length)
        {
            return false;
        }

        if (string.Compare(sql, pos, keyword, 0, keyword.Length, StringComparison.OrdinalIgnoreCase) != 0)
        {
            return false;
        }

        int end = pos + keyword.Length;
        if (end < sql.Length && IsIdentChar(sql[end]))
        {
            return false;
        }

        pos = end;
        return true;
    }

    private static string ReadIdentifier(string sql, ref int pos)
    {
        if (pos >= sql.Length)
        {
            return string.Empty;
        }

        if (sql[pos] == '"')
        {
            int endQuote = sql.IndexOf('"', pos + 1);
            if (endQuote < 0)
            {
                throw new FormatException("Unterminated quoted identifier.");
            }

            string quoted = sql[(pos + 1)..endQuote];
            pos = endQuote + 1;
            return quoted;
        }

        int start = pos;
        while (pos < sql.Length && IsIdentChar(sql[pos]))
        {
            pos++;
        }

        return sql[start..pos];
    }

    private static int FindMatchingParen(string sql, int openIndex)
    {
        int depth = 0;
        bool inSingle = false;
        bool inDouble = false;
        for (int i = openIndex; i < sql.Length; i++)
        {
            char c = sql[i];
            if (inSingle)
            {
                if (c == '\'' && i + 1 < sql.Length && sql[i + 1] == '\'')
                {
                    i++;
                }
                else if (c == '\'')
                {
                    inSingle = false;
                }

                continue;
            }

            if (inDouble)
            {
                if (c == '"')
                {
                    inDouble = false;
                }

                continue;
            }

            if (c == '\'')
            {
                inSingle = true;
            }
            else if (c == '"')
            {
                inDouble = true;
            }
            else if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
        }

        return -1;
    }

    private static bool IsIdentChar(char c) => char.IsLetterOrDigit(c) || c == '_';
}
